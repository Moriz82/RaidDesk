# RaidDesk Revamp Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the eight overlapping pages with Raid, Quests, Stash and Progress, led by a raid plan of 3-6 quests that fit together.

**Architecture:** A new pure planner class scores quests per map and picks a compatible set; the page freezes that set when a raid loads and asks about it afterwards. Existing endpoints, stores and parsers stay. The front end stays plain scripts sharing globals, split one file per page.

**Tech Stack:** .NET 10 minimal API, xUnit, plain HTML/CSS/JS, no build step.

**Spec:** docs/superpowers/specs/2026-12-21-raiddesk-revamp-design.md

## Global Constraints

- No new runtime dependencies, framework or build step.
- Read-only towards the game: no memory reading, input or overlay.
- Existing `data` files load unchanged. The recap never completes anything without a click.
- 1920x1080 Firefox is the main target. Test only with `--port 5099 --data <copy> --no-browser`.
- Old hashes keep working.

## Review Focus

- Fewer than 3 quests fit a map: show what there is, never pad with unrelated ones. (Task 1)
- Progress changes mid-raid (a screenshot ticks an objective): the frozen plan must not swap quests. (Task 3)
- Page opened after the raid ended, so no snapshot exists: the recap says so and uses the current plan. (Task 3)
- No stash scan: the packing list shows one plain list, not everything as "missing". (Task 2, 3)
- Story goal with no ending picked: falls back to all story quests, no error. (Task 1)

---

### Task 1: Raid planner

**Files:** Create `RaidDesk/Planning/RaidPlanner.cs`; Modify `RaidDesk/Planning/Story.cs`; Test `RaidDesk.Tests/RaidPlannerTests.cs`

**Interfaces - Produces:**
- `enum RaidGoal { Quick, Kappa, Story }`
- `record RaidPick(string TaskId, string Name, string Trader, string Status, int? Percent, bool Kappa, double Score, bool Finishes, string[] Why, string[] MissingKeys)`
- `record RaidSuggestion(string MapName, string[] MapIds, double Score, RaidPick[] Picks, RaidPick[] Others)`; `Others` is every other quest with work there, best first.
- `static RaidSuggestion[] RaidPlanner.Suggest(GameDataSnapshot d, ModeProgress p, RaidGoal goal, IReadOnlyDictionary<string,int>? stash = null, StoryFocus? story = null)`, best map first
- `record StoryFocus(HashSet<string> TaskIds, HashSet<string> MapNames)`; `StoryFocus StoryData.FocusFor(GameDataSnapshot d, ModeProgress p)`

**Scoring (per quest, per map name):**
- Raid work = open, visible, non-optional objectives not of type `giveItem`, `giveQuestItem`, `buildWeapon`, and not Arena-only. Skip a quest with no such work on the map.
- An objective with no map counts everywhere, but a quest needs at least one objective tied to this map to be a candidate.
- Base 10; +30 if all its raid work can be done here ("can finish here"); +20 x progress (percent, else done/count share); +min(unlocks, 20); -4 per open objective here after the first; -min(remaining kills or items, 15).
- Missing keys (scan present, key not in it): -8 each, max -24. No scan: no penalty.
- Not started yet: -12, with why "accept from {trader} first".
- Kappa: quests that are Kappa or lead to one x1.6, others x0.4. Story: focus quests or ones leading to them x2, others x0.6; map score x1.25 if in `MapNames`.
- Picking is greedy: value + closeness, where closeness = 15 x max(0, 1 - d/300) and d is the shortest distance between its spots and any picked quest's spots. Take up to 6. After 3, stop when the next one is worth under 40% of the best pick. Each of the top 8 quests is tried as the first pick and the best set wins.
- Never pick two quests that fail each other (`FailsWhen`).
- Leave out maps without extracts, "Tutorial" maps, "Ground Zero" from level 21, and "Ground Zero 21+" below it.

**Steps:**
- [ ] Failing tests: `Picks_at_most_six`; `Fewer_than_three_are_not_padded`; `Quest_you_can_finish_beats_one_you_cannot`; `Close_quests_are_picked_together`; `Kappa_goal_prefers_quests_that_lead_to_kappa`; `Missing_key_lowers_a_quest_only_with_a_scan`; `Quests_that_fail_each_other_are_not_both_picked`; `Hand_in_only_quests_are_not_raid_work`; `Story_focus_skips_quests_you_must_not_do` ("Do NOT complete" lines); `Story_focus_without_an_ending_works`
- [ ] `dotnet test` fails to compile, implement, `dotnet test` passes, commit

### Task 2: Endpoints

**Files:** Modify `RaidDesk/Program.cs`

**Produces:**
- `GET /api/raidplan?goal=quick|kappa|story` -> `{ goal, scanned, maps: RaidSuggestion[] }`
- `GET /api/setup` gains `scanned` (bool), and `have` (int) on each `bring` and `keys` row
- `GET /api/search?q=` -> `{ quests: [{id,name,trader,status,kappa}], items: [{id,name,shortName,iconLink,bg,isKey}] }`, up to 8 each, names starting with the text first; under 2 characters gives empty lists

- [ ] Implement; check each with curl against the data copy, including an unknown goal (treated as quick) and `q=a`; commit

### Task 3: Shell and Raid page

**Files:** Modify `wwwroot/index.html`, `app.js`, `map.js`; Create `wwwroot/raid.js`, `search.js`, `pages.css`

**Produces (globals later tasks use):**
- Routes `#raid`, `#raid/map`, `#quests[/id]`, `#stash/{keep|handin|build|sell|all}`, `#progress/{overview|story|choices|settings}`; `go(route)`, `view`, `sub`, `subnav(items)`
- `ALIAS` = now->raid, map->raid/map, items->stash/keep, hideout->stash/build, story->progress/story, profile->progress/settings
- `planFor(mapName)` -> `{ids, extract, manual}`, `setInPlan(mapName, id, yes)`, `resetPlan(mapName)`, stored in `rd.plan` per mode; not manual means follow the suggestion
- `freezeRaid()` when a raid loads: saves map, ids and objective counts to `rd.raid`

- [ ] Plan view: goal switch, map buttons, picks with reasons, "Add another quest" list, Have / Missing packing list, side column with rewards and hand-ins that are ready
- [ ] Map view: rail and Raid page share `planFor`; next stop in large text during a raid
- [ ] Recap after a raid: each planned objective with its counter, what was already recorded, Failed per quest, Finish
- [ ] Search box, opened with `/`
- [ ] Check in Firefox on the data copy, no console errors; commit

### Task 4: Map label clutter

**Files:** Create `wwwroot/maplabels.js`; Modify `map.js`

**Produces:** `placeLabels(list)` with `{x, y, w, h, priority, html(x, y), alts}`; highest priority first, tries the alternatives, drops what still overlaps. Extracts are never dropped. Hazard labels: at most one per name within 260 screen pixels.

- [ ] Implement; compare Interchange and Streets screenshots before and after; commit

### Task 5: Quests page

**Files:** Create `wwwroot/quests.js`; Modify `app.js`

- [ ] "Almost done" first (active, and at least 60% or one objective left), then groups by map or trader with progress bars; filters for status, text, Kappa
- [ ] Details panel: reuses `cardHtml`, plus counters, status buttons, blockers and wiki link; `#quests/<id>` opens it
- [ ] Sweep and undo stay, under "Catch up from screenshots"; check in Firefox; commit

### Task 6: Stash page

**Files:** Create `wwwroot/stash.js`; Modify `items.js`, `hideout.js`, `app.js`

- [ ] Shared header with scan status and the tabs Keep (Items grid, wishlist, locks), Hand in, Build (Hideout), Sell (full list, lock buttons), plus All items for scan corrections
- [ ] Check every old control still works (lock, wishlist, steppers, add by hand, rescan, clear, station levels); commit

### Task 7: Progress page and cleanup

**Files:** Create `wwwroot/progress.js`; Modify `story.js`, `app.js`, `app.css`, `README.md`

- [ ] Overview: Kappa progress and what is next for it, trader levels, raids, Arena, activity. Story and Choices tabs. Settings tab.
- [ ] Larger type scale; remove CSS and JS the old pages used
- [ ] README describes the four pages; `dotnet test` passes; every page checked in Firefox; one review of the whole change; push

# RaidDesk revamp: design

Status: approved 2026-12-21.

## Why

The player should glance at the second monitor and know what to do next, without digging. Today the
data is good but nothing is prioritised: the raid plan ticks every active quest on a map, and "what do
I need" is spread over four pages.

## Goals

Four pages replace eight:

1. **Raid**
   - Picks a map and the 3-6 quests that fit together best: closeness of their spots, progress so far,
     keys owned, what they unlock.
   - Goal switch: *Most quests quickly* (default), *Kappa*, *Story ending*.
   - One packing list, split into Have and Missing.
   - When a raid loads it becomes the map, with less label clutter and large next-stop text.
   - After the raid, a short recap where the player confirms what got done.
2. **Quests**: grouped by map or trader, progress bars, a details panel, "almost done" at the top.
3. **Stash**: Items, Stash and Hideout combined into Keep, Hand in, Build, Sell.
4. **Progress**: Kappa, story, traders, raid history, settings.

Also: one search box for any quest, item or key. Same dark Tarkov look, bigger text, less clutter.

## Non-goals

- Rewriting log reading, screenshot reading, game data, wiki or map art.
- New runtime dependencies, a front-end framework or a build step.

## Anti-goals

- Touching the game: no memory reading, no input, no overlay. Logs stay read-only.
- Losing or silently changing saved progress. The recap never completes anything unconfirmed.
- Losing something the old pages could do: corrections, sweep and undo, locks, wishlist, Arena,
  quest choices, item checks, manual item counts, rescan.

## Constraints

- .NET 10 service with plain HTML/CSS/JS, served on 127.0.0.1 only.
- Designed for 1920x1080 on a second monitor, in Firefox.
- Existing `data` files load unchanged; new fields are optional.
- Old links (`#now`, `#map`, `#items`, `#hideout`, `#story`, `#profile`) go to the matching new page.

## Approaches

1. **Rebuild the pages on the existing engine (chosen).** Fixes the real problem, keeps verified log and
   scan code. Costs a large front-end change.
2. **Restyle the eight pages.** Cheapest, but the overlap and the 26-quest "plan" remain.
3. **Start over with a new stack.** Most freedom, but throws away working, tested parsing, and the
   current app is already fast.

## Left to the builder

Scoring weights, exact layout, how files are split, and how label clutter is reduced on the map.

'use strict';

// ---------- Quest cards: hover anything with data-card="<quest id>" to see the quest laid out like the
// game's Tasks tab (picture, trader's words, objectives with progress, starting gear, rewards, keys). ----------
// Loaded after app.js and shares its helpers ($, esc, api, tile, plural, ...).

const cardCache = new Map(); // quest id -> Promise of /api/tasks/{id}/card
const wikiCache = new Map(); // "quest id|map id" -> Promise of /api/wiki/task/{id}?map= (null when the wiki has nothing)

function getCard(id) {
  if (!cardCache.has(id)) {
    cardCache.set(id, api.get(`/api/tasks/${encodeURIComponent(id)}/card`).catch((e) => { cardCache.delete(id); throw e; }));
  }
  return cardCache.get(id);
}

/** The quest's wiki page. With a map id it also says which photos show each of the quest's spots on that map (bySpot). */
function getWiki(id, map = '') {
  const key = `${id}|${map}`;
  if (!wikiCache.has(key)) {
    const q = map ? `?map=${encodeURIComponent(map)}` : '';
    wikiCache.set(key, fetch(`/api/wiki/task/${encodeURIComponent(id)}${q}`)
      .then((r) => (r.status === 200 ? r.json() : null))
      .catch(() => { wikiCache.delete(key); return null; }));
  }
  return wikiCache.get(key);
}

/** Progress changed: cards are rebuilt the next time they're shown. Wiki pages don't change with it. */
function forgetCards() {
  cardCache.clear();
  setupKey = null; // the map rail's "take with you" list drops finished objectives
}

const CARD_STATUS = { active: 'active!', available: 'available', locked: 'locked', completed: 'completed', failed: 'failed!' };
const nf = (n) => Number(n).toLocaleString('en-US');

function cardItem(i, note = '') {
  return `<div class="tc-item">${tile(i.iconLink, i.bg, '', i.name)}<span>${esc(i.name)}${i.count > 1 ? ` (${nf(i.count)})` : ''}${note ? `<small>${esc(note)}</small>` : ''}</span></div>`;
}

function cardObjective(o) {
  const done = o.done >= o.count;
  const pct = Math.round((Math.min(o.done, o.count) / o.count) * 100);
  return `<div class="tc-obj ${done ? 'done' : ''}">
    <span class="tc-otext">${esc(o.text)}${o.optional ? ' <i>(optional)</i>' : ''}${o.foundInRaid ? ' <span class="tag fir">found in raid</span>' : ''}</span>
    ${o.count > 1 ? `<span class="tc-bar"><i style="width:${pct}%"></i></span><span class="tc-count">${nf(o.done)}/${nf(o.count)}</span>` : ''}
    <span class="tc-tick" aria-label="${done ? 'done' : 'not done'}">${done ? '✓' : ''}</span>
  </div>`;
}

/** Warnings: things that fail the quest or waste the raid. Always shown, never behind a click. */
function warnHtml(lines) {
  const list = [...new Set(lines.filter(Boolean))];
  return list.length ? `<ul class="warn-list">${list.map((w) => `<li>${esc(w)}</li>`).join('')}</ul>` : '';
}

/**
 * "Take with you" for a raid (/api/setup for several quests): warnings first, then the items and keys as tiles,
 * then gear/weapon/time conditions behind a click when there are many. '' when there's nothing to take or mind.
 */
function loadoutHtml(s, { title = 'Take with you' } = {}) {
  if (!s) return '';
  const lines = [...s.wear, ...s.weapon, ...s.conditions];
  const tips = s.tips ?? [];
  const items = [...s.bring.map((b) => ({ ...b, why: b.forWhat.join('\n') })), ...s.keys.map((k) => ({ ...k, count: 1, why: `Key for ${k.forWhat.join(', ')}` }))];
  if (!items.length && !lines.length && !s.warnings.length && !tips.length) return '';
  const count = (i) => (s.scanned && i.have < i.count && i.count > 1 ? `${i.have}/${i.count}` : i.count > 1 ? i.count : '');
  const cells = (list) => `<div class="loadout">${list.map((i) => `<span class="loadout-item" title="${esc(`${i.name}\n${i.why}`)}">${tile(i.icon, i.bg, count(i), i.name)}<span class="loadout-name">${esc(i.name)}</span></span>`).join('')}</div>`;
  // With a stash scan: what you still have to get, apart from what's already there.
  const missing = s.scanned ? items.filter((i) => i.have < i.count) : [];
  const have = items.filter((i) => !missing.includes(i));
  const pack = (title, cls, list) => (list.length ? `<div class="pack ${cls}"><p class="pack-h">${title} <b>${list.length}</b></p>${cells(list)}</div>` : '');
  const packing = !items.length ? '' : !s.scanned ? cells(items)
    : `<div class="pack-cols">${pack('Missing', 'missing', missing)}${pack('In your stash', '', have)}</div>`;
  const rows = (list) => `<ul class="setup-rows">${list.map((l) => `<li><b>${esc(l.task)}</b> ${esc(l.text)}</li>`).join('')}</ul>`;
  // Up front: what fails a quest, and what to take. Behind a click: conditions and tips.
  return `
    <h2 class="h">${esc(title)}<small>${items.length ? plural(items.length, 'item') : ''}</small></h2>
    ${s.warnings.length ? warnHtml(s.warnings.map((w) => `${w.task}: ${w.text}`)) : ''}
    ${packing}
    ${lines.length ? `<details class="conds" ${lines.length <= 3 ? 'open' : ''}><summary>${plural(lines.length, 'condition')}: gear, weapon, time</summary>${rows(lines)}</details>` : ''}
    ${tips.length ? `<details class="conds"><summary>${plural(tips.length, 'tip')} from the wiki</summary>${rows(tips)}</details>` : ''}`;
}

/** What to take and how to go in: items (as tiles), keys, gear to wear, weapon, conditions. */
function setupHtml(s, { compact = false } = {}) {
  if (!s) return '';
  const items = [...s.bring, ...s.keys];
  const rows = [
    ...s.wear.map((l) => l.text),
    ...s.weapon.map((l) => l.text),
    ...s.conditions.map((l) => l.text),
  ];
  if (!items.length && !rows.length) return '';
  return `<div class="setup ${compact ? 'compact' : ''}">
    ${items.length ? `<div class="setup-items">${items.map((i) => `<span class="setup-item" title="${esc(`${i.name}: ${i.for}`)}">${tile(i.icon, i.bg, i.count > 1 ? i.count : '', i.name)}<span>${esc(i.name)}</span></span>`).join('')}</div>` : ''}
    ${rows.length ? `<ul class="setup-rows">${rows.map((r) => `<li>${esc(r)}</li>`).join('')}</ul>` : ''}
  </div>`;
}

/** Every warning for a quest: hand-checked notes, the game data's fail rules, and the wiki's (when the notes have none). */
function questWarnings(c, wiki) {
  return [...(c.warnings ?? []), ...(c.setup?.fails ?? []).map((f) => f.text), ...(c.warnings?.length ? [] : wiki?.warnings ?? [])];
}

/** steps: the quest page's own objective controls, shown instead of the card's list. */
function cardHtml(c, wiki, steps = '') {
  const r = c.rewards;
  const rewards = [
    r.xp ? `<div class="tc-item"><span class="tile tc-exp">EXP</span><span><small>Experience</small>+${nf(r.xp)}</span></div>` : '',
    ...r.standing.filter((s) => s.value).map((s) => `<div class="tc-item"><span class="tile tc-rep">${s.value > 0 ? '▲' : '▼'}</span><span><small>${esc(s.trader)}</small>${s.value > 0 ? '+' : ''}${s.value.toFixed(2)}</span></div>`),
    ...r.items.map((i) => cardItem(i)),
  ].join('');
  const unlocks = [
    r.offers ? `${plural(r.offers, 'trader offer')} unlocked` : '',
    r.crafts ? `${plural(r.crafts, 'craft')} unlocked` : '',
    ...r.skills,
    ...r.traders.map((t) => `${t} unlocked`),
  ].filter(Boolean);
  const where = c.map ?? (c.maps.length ? c.maps.slice(0, 3).join(', ') + (c.maps.length > 3 ? ' +' : '') : 'Any location');
  const dialogue = wiki === undefined ? '<span class="faint">Loading the trader\'s words from the wiki…</span>' : esc(wiki?.dialogue ?? '');
  const objectives = c.objectives.filter((o) => !o.optional || o.done < o.count);
  return `
    <header class="tc-head">
      <span class="tc-name">${esc(c.name)}</span>
      <span class="tc-map">${esc(where)}</span>
      <span class="tc-status ${esc(c.status)}">${esc(CARD_STATUS[c.status] ?? c.status)}</span>
    </header>
    <div class="tc-top">
      ${c.image ? `<img class="tc-img" src="${esc(c.image)}" alt="">` : ''}
      <div class="tc-text">
        <p class="tc-meta">${esc(c.trader)}${c.minLevel > 1 ? `, level ${c.minLevel}` : ''}${c.kappa ? ' <span class="tag quest">Kappa</span>' : ''}${c.lightkeeper ? ' <span class="tag">Lightkeeper</span>' : ''}${c.percent > 0 && !steps ? ` <span class="pct">${c.percent}%</span>` : ''}</p>
        <p class="tc-dialogue">${dialogue}</p>
      </div>
    </div>
    <div class="tc-warn">${warnHtml(questWarnings(c, wiki))}</div>
    ${steps}
    ${c.howTo?.length ? `<h4>How to do it</h4><ol class="howto">${c.howTo.map((h) => `<li>${esc(h)}</li>`).join('')}</ol>` : ''}
    ${setupHtml(c.setup) ? `<h4>Take with you</h4>${setupHtml(c.setup)}` : ''}
    ${c.start.length ? `<h4>Initial equipment</h4><div class="tc-items">${c.start.map((i) => cardItem(i)).join('')}</div>` : ''}
    ${steps ? '' : `<h4>Objective(s)</h4>
    <div class="tc-objs">${objectives.map(cardObjective).join('')}</div>`}
    ${c.setup?.handIn?.length ? `<h4>Hand in</h4><div class="tc-items">${c.setup.handIn.map((i) => cardItem({ ...i, iconLink: i.icon }, i.foundInRaid ? 'found in raid' : '')).join('')}</div>` : ''}
    <h4>Rewards</h4>
    <div class="tc-items">${rewards || '<span class="faint">None listed</span>'}</div>
    ${unlocks.length ? `<p class="tc-unlocks">${esc(unlocks.join(', '))}</p>` : ''}`;
}

let cardEl = null;
let cardFor = null;     // quest id of the card on screen (or being loaded)
let cardAnchor = null;  // element it was opened for
let cardHover = null;   // [data-card] element under the pointer
let cardTimer = 0;

function cardBox() {
  if (!cardEl) {
    cardEl = document.createElement('div');
    cardEl.className = 'taskcard';
    cardEl.hidden = true;
    cardEl.setAttribute('role', 'tooltip');
    // The picture changes the card's height once it loads.
    cardEl.addEventListener('load', () => { if (cardAnchor && !cardEl.hidden) placeCard(); }, true);
    document.body.append(cardEl);
  }
  return cardEl;
}

async function showTaskCard(id, anchor) {
  const el = cardBox();
  cardFor = id;
  cardAnchor = anchor;
  let c;
  try {
    c = await getCard(id);
  } catch {
    return;
  }
  if (cardFor !== id) return;
  const wiki = getWiki(id);
  el.innerHTML = cardHtml(c, undefined);
  el.hidden = false;
  placeCard();
  const w = await wiki;
  if (cardFor !== id) return;
  const d = el.querySelector('.tc-dialogue');
  if (d) d.innerHTML = esc(w?.dialogue ?? '');
  const warn = el.querySelector('.tc-warn');
  if (warn) warn.innerHTML = warnHtml(questWarnings(c, w));
  placeCard();
}

function hideTaskCard() {
  cardFor = null;
  cardAnchor = null;
  if (cardEl) cardEl.hidden = true;
}

// Beside what you hovered (right if there's room, else left), never off screen and never over it.
function placeCard() {
  const el = cardEl;
  if (!el || !cardAnchor?.isConnected) { hideTaskCard(); return; }
  const r = cardAnchor.getBoundingClientRect();
  const w = el.offsetWidth, h = el.offsetHeight, vw = innerWidth, vh = innerHeight, gap = 12;
  let left;
  let top = Math.min(Math.max(8, r.top - 8), vh - h - 8);
  if (r.right + gap + w <= vw - 8) left = r.right + gap;
  else if (r.left - gap - w >= 8) left = r.left - gap - w;
  else {
    // No room at the sides: above or below it instead.
    left = Math.min(Math.max(8, r.left), vw - w - 8);
    top = r.bottom + gap + h <= vh - 8 ? r.bottom + gap : Math.max(8, r.top - gap - h);
  }
  el.style.left = `${Math.round(left)}px`;
  el.style.top = `${Math.round(Math.max(8, top))}px`;
}

// Hover intent: a short pause before the first card, then cards follow the pointer quickly.
document.addEventListener('mouseover', (e) => {
  const el = e.target.closest?.('[data-card]') ?? null;
  if (el === cardHover) return;
  cardHover = el;
  clearTimeout(cardTimer);
  if (!el) { cardTimer = setTimeout(hideTaskCard, 90); return; }
  cardTimer = setTimeout(() => showTaskCard(el.dataset.card, el), cardFor ? 80 : 320);
});
document.addEventListener('mouseout', (e) => {
  if (e.relatedTarget) return; // left the window
  cardHover = null;
  clearTimeout(cardTimer);
  hideTaskCard();
});
document.addEventListener('scroll', () => { if (cardFor) placeCard(); }, true);
window.addEventListener('hashchange', hideTaskCard);

'use strict';

// ---------- helpers ----------

const $ = (sel, el = document) => el.querySelector(sel);
const $$ = (sel, el = document) => [...el.querySelectorAll(sel)];
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const rub = (n) => (n == null ? '?' : Math.round(n).toLocaleString('en-US') + ' ₽');
const plural = (n, one, many = one + 's') => `${n} ${n === 1 ? one : many}`;
// Tarkov's own screenshot key, read from its Control.ini (e.g. Insert).
const shotKey = () => (state?.screenshotKeys?.length ? state.screenshotKeys.map((k) => `<kbd>${esc(k)}</kbd>`).join(' or ') : 'your screenshot key');
const ago = (iso) => {
  if (!iso) return 'never';
  const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 45) return 'just now';
  if (s < 3600) return `${Math.round(s / 60)} min ago`;
  if (s < 86400) return `${Math.round(s / 3600)} h ago`;
  return new Date(iso).toLocaleDateString();
};
const clock = (ms) => {
  const t = Math.max(0, Math.floor(ms / 1000));
  return `${Math.floor(t / 60)}:${String(t % 60).padStart(2, '0')}`;
};

const api = {
  async get(path) {
    const r = await fetch(path);
    if (r.status === 503) throw new Error('Game data is still loading. This page fills in by itself.');
    if (!r.ok) throw new Error(`Couldn't load ${path} (${r.status}).`);
    return r.json();
  },
  post(path, body) {
    return fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });
  },
};

/** An item drawn like it is in the stash: its icon on its in-game background, count bottom-right. */
function tile(icon, bg, n, title, cls = '') {
  return `<span class="tile bg-${esc(bg || 'default')} ${cls}" title="${esc(title)}">${icon ? `<img src="${esc(icon)}" alt="" loading="lazy">` : ''}${n != null && n !== '' ? `<b class="n">${esc(n)}</b>` : ''}</span>`;
}

// Roubles, dollars, euros: stash scans don't count money (stack numbers are too small to read reliably).
const MONEY = new Set(['5449016a4bdc2d6f028b456f', '5696686a4bdc2da3298b456a', '569668774bdc2da2298b4568']);
const isMoney = (i) => MONEY.has(i.itemId);

function haveClass(have, need) {
  if (have >= need) return 'have-all';
  return have > 0 ? 'have-some' : '';
}

// ---------- state and navigation ----------

// Four pages; the part after the slash picks a tab (or a quest). Old addresses still work.
const SUBS = {
  raid: ['plan', 'map'],
  quests: null, // #quests/<quest id>
  stash: ['keep', 'handin', 'build', 'sell', 'all'],
  progress: ['overview', 'story', 'choices', 'settings'],
};
const ALIAS = {
  now: 'raid', map: 'raid/map', items: 'stash/keep', hideout: 'stash/build', story: 'progress/story', profile: 'progress/settings',
};
let state = null;
let view = 'raid';
let sub = 'plan';
let maps = [];
let mapNames = {};
let mapId = null;        // map shown on the map
let lastPhase = null;
const lastSub = {};      // the tab each page was left on

const main = $('#main');
const routeKey = () => `${view}/${sub}`;
const onMap = () => view === 'raid' && sub === 'map';

function go(name) {
  if (location.hash !== '#' + name) location.hash = name;
  else route();
}

function route() {
  const raw = decodeURIComponent(location.hash.slice(1));
  const [v, s = ''] = (ALIAS[raw] ?? raw).split('/');
  const before = routeKey();
  view = v in SUBS ? v : 'raid';
  // The Raid page always opens on the plan, unless a raid is running; the others remember their tab.
  if (view === 'quests') sub = s;
  else if (SUBS[view].includes(s)) sub = s;
  else if (view === 'raid') sub = state && RAIDING.includes(state.raid.phase) && state.raid.mapId && s !== 'plan' ? 'map' : 'plan';
  else sub = lastSub[view] ?? SUBS[view][0];
  lastSub[view] = sub;
  for (const a of $$('#tabs a')) {
    if (a.dataset.view === view) a.setAttribute('aria-current', 'page');
    else a.removeAttribute('aria-current');
  }
  if (before !== routeKey()) main.scrollTop = 0;
  render();
}
window.addEventListener('hashchange', route);

/** A page's tabs, as links so the address always says where you are. */
const subnav = (tabs) => `<nav class="subnav" aria-label="Sections">${tabs.map(([key, label, note = '']) =>
  `<a href="#${view}/${key}" ${sub === key ? 'aria-current="page"' : ''}>${esc(label)}${note !== '' ? `<span class="count">${esc(note)}</span>` : ''}</a>`).join('')}</nav>`;

/** Puts a page on screen, unless you've moved on while it loaded. Panes marked data-scroll stay where they were. */
function show(key, html) {
  if (key !== routeKey()) return false;
  const kept = Object.fromEntries($$('[data-scroll]', main).map((p) => [p.dataset.scroll, p.scrollTop]));
  main.innerHTML = html;
  for (const p of $$('[data-scroll]', main)) p.scrollTop = kept[p.dataset.scroll] ?? 0;
  return true;
}

const PAGE = {
  raid: () => (sub === 'map' ? renderMap() : renderRaid()),
  quests: () => renderQuests(),
  stash: () => ({ keep: renderItems, handin: renderHandIn, build: renderHideout, sell: renderSell, all: renderAllItems })[sub](),
  progress: () => ({ overview: renderOverview, story: renderStory, choices: renderStory, settings: renderSettings })[sub](),
};

async function render() {
  const key = routeKey();
  try {
    await PAGE[view]();
  } catch (e) {
    show(key, `<p class="empty">${esc(e.message)}</p>`);
  }
}

// ---------- top bar ----------

const RAIDING = ['Loading', 'Matching', 'InRaid'];

async function refreshState() {
  state = await api.get('/api/state');
  $('#mode').value = state.mode;
  const level = $('#level');
  if (document.activeElement !== level) level.value = state.level ?? '';
  level.placeholder = state.levelFloor > 1 ? `≥${state.levelFloor}` : '?';
  level.title = state.level
    ? 'Your level, as you typed it. Update it when you level up.'
    : state.levelFloor > 1
      ? `The game doesn't log your level. ${state.levelBecause ?? 'Your quests'} needs level ${state.levelFloor}, so you're at least that.`
      : "The game doesn't log your level; type it here.";

  const signal = $('#signal');
  if (!state.logsFolder) {
    signal.className = 'signal bad';
    signal.textContent = 'No game logs yet';
    signal.title = 'They appear once you launch Escape from Tarkov.';
  } else if (!['fresh', 'cached'].includes(state.data.status)) {
    signal.className = 'signal warn';
    signal.textContent = 'Game data ' + state.data.status;
    signal.title = state.data.error ?? '';
  } else {
    signal.className = 'signal ok';
    signal.textContent = 'Logs';
    signal.title = `Reading ${state.logsFolder}. Last event ${ago(state.lastLogEventAt)}. Game data from tarkov.dev, ${ago(state.data.fetchedAt)}.`;
  }

  updateRaidPill();
  autoSwitch();
}

// Arena runs on its own logs; this pill shows while you're queueing or playing a match.
const ARENA_BUSY = ['Matching', 'Loading', 'InMatch'];
function updateArenaPill() {
  const pill = $('#arenaPill');
  const a = state?.arena;
  const cur = a?.current;
  if (!a?.open || !ARENA_BUSY.includes(a.phase)) { pill.hidden = true; return; }
  pill.hidden = false;
  if (a.phase === 'InMatch' && cur?.startedAt) {
    const t = clock(Date.now() - new Date(cur.startedAt).getTime());
    pill.className = 'raidpill arena';
    pill.textContent = `Arena ${cur.modeName}, ${cur.mapName} ${t}`;
    const el = $('#arenaClock');
    if (el) el.textContent = t;
  } else {
    pill.className = 'raidpill arena loading';
    pill.textContent = a.phase === 'Matching' ? 'Arena: finding a match' : `Arena: loading ${cur?.mapName ?? ''}`;
  }
}
$('#arenaPill').addEventListener('click', () => go('raid/plan'));

function updateRaidPill() {
  updateArenaPill();
  const pill = $('#raidPill');
  const raid = state?.raid;
  if (!raid || !RAIDING.includes(raid.phase)) { pill.hidden = true; return; }
  pill.hidden = false;
  if (raid.phase === 'InRaid' && raid.startedAt) {
    pill.className = 'raidpill live';
    pill.textContent = `${raid.mapName ?? 'In raid'} ${clock(Date.now() - new Date(raid.startedAt).getTime())}`;
  } else {
    pill.className = 'raidpill loading';
    pill.textContent = `${raid.phase === 'Matching' ? 'Matching' : 'Loading'} ${raid.mapName ?? ''}`;
  }
}

function autoSwitch() {
  const phase = state.raid.phase;
  const first = lastPhase === null;
  const changed = phase !== lastPhase;
  lastPhase = phase;
  if (!changed) return;
  if (RAIDING.includes(phase) && state.raid.mapId) {
    // With auto-switch off, a map you're looking at stays.
    if (state.settings.autoSwitchViews || !onMap()) mapId = state.raid.mapId;
    freezeRaid();
    if (first) return; // the first route() opens the map by itself
    if (state.settings.autoSwitchViews && !onMap()) go('raid/map');
    else if (onMap()) render();
  } else if (phase === 'Ended' && !first && state.settings.autoSwitchViews && onMap()) {
    go('raid/plan');
  }
}

$('#raidPill').addEventListener('click', () => { mapId = state.raid.mapId ?? mapId; go('raid/map'); });
$('#mode').addEventListener('change', async (e) => {
  await api.post('/api/mode', { status: e.target.value });
  await refreshState();
  render();
});
$('#level').addEventListener('change', async (e) => {
  const v = parseInt(e.target.value, 10);
  if (v >= 1 && v <= 100) await api.post('/api/profile', { level: v });
});

/** "87%" from the quest's bar on your Tasks tab, as of your last screenshot of it. */
const pctTag = (t) => (t.percent > 0 ? ` <span class="pct" title="Progress bar on your Tasks tab, from your last screenshot of it">${t.percent}%</span>` : '');

async function loadMaps() {
  try {
    maps = await api.get('/api/maps');
    mapNames = Object.fromEntries(maps.map((m) => [m.id, m.name]));
  } catch {
    maps = [];
  }
}

// ---------- live updates ----------

let renderTimer = null;
function scheduleRender(views) {
  if (views && !views.includes(view)) return;
  clearTimeout(renderTimer);
  renderTimer = setTimeout(() => {
    // Don't rebuild the page under you while you're typing in it.
    const el = document.activeElement;
    const typing = el && main.contains(el) && (el.tagName === 'SELECT' || (el.tagName === 'INPUT' && el.type !== 'checkbox'));
    if (typing) { scheduleRender(views); return; }
    render();
  }, 300);
}

function connect() {
  const es = new EventSource('/api/events');
  es.addEventListener('state', async () => { await refreshState(); scheduleRender(['stash', 'progress']); });
  es.addEventListener('raid', async () => { await refreshState(); scheduleRender(['raid']); });
  es.addEventListener('arena', async () => { await refreshState(); if (!onMap()) scheduleRender(['raid', 'progress']); });
  es.addEventListener('position', async () => { await refreshState(); spotToast(); onPosition(); });
  es.addEventListener('progress', async () => { forgetCards(); await refreshState(); scheduleRender(); });
  es.addEventListener('stash', async () => { forgetCards(); await refreshState(); scheduleRender(); });
  es.addEventListener('itemcheck', () => onItemCheck());
  es.addEventListener('data', async () => { await loadMaps(); await refreshState(); scheduleRender(); });
  es.onerror = () => {
    const signal = $('#signal');
    signal.className = 'signal bad';
    signal.textContent = 'RaidDesk stopped';
    signal.title = 'Start it again with the RaidDesk shortcut. This page reconnects by itself.';
  };
  es.onopen = () => refreshState().catch(() => {});
}

(async function start() {
  try {
    await refreshState();
    await loadMaps();
  } catch (e) {
    main.innerHTML = `<p class="empty">${esc(e.message)}</p>`;
  }
  route();
  connect();
  setInterval(() => refreshState().catch(() => {}), 30000);
})();

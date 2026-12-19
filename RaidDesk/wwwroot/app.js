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

const VIEWS = ['now', 'map', 'quests', 'items', 'stash', 'hideout', 'story', 'profile'];
let state = null;
let view = 'now';
let maps = [];
let mapNames = {};
let mapId = null;        // map shown on the Map view
let nowGroup = null;     // map chosen in the Now briefing
let lastPhase = null;
const openQuests = new Set();
const questFilter = { text: '', status: 'actionable', trader: '', kappa: false };
const stashFilter = { bucket: 'all', add: '' };

const main = $('#main');

function go(name) {
  if (location.hash !== '#' + name) location.hash = name;
  else route();
}

function route() {
  const h = location.hash.replace('#', '');
  view = VIEWS.includes(h) ? h : 'now';
  for (const a of $$('#tabs a')) {
    if (a.dataset.view === view) a.setAttribute('aria-current', 'page');
    else a.removeAttribute('aria-current');
  }
  main.scrollTop = 0;
  render();
}
window.addEventListener('hashchange', route);

async function render() {
  try {
    switch (view) {
      case 'now': return await renderNow();
      case 'map': return await renderMap();
      case 'stash': return await renderStash();
      case 'hideout': return await renderHideout();
      case 'story': return await renderStory();
      case 'quests': return await renderQuests();
      case 'items': return await renderItems();
      case 'profile': return await renderProfile();
    }
  } catch (e) {
    main.innerHTML = `<p class="empty">${esc(e.message)}</p>`;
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
  $('#faction').value = state.faction ?? '';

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
$('#arenaPill').addEventListener('click', () => go('now'));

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
  const changed = lastPhase !== null && phase !== lastPhase;
  if (state.settings.autoSwitchViews && changed) {
    if (RAIDING.includes(phase) && state.raid.mapId) {
      mapId = state.raid.mapId;
      if (view !== 'map') go('map'); else render();
    } else if (phase === 'Ended' && view === 'map') {
      go('now');
    }
  }
  if (lastPhase === null && RAIDING.includes(phase) && state.raid.mapId) mapId = state.raid.mapId;
  lastPhase = phase;
}

$('#raidPill').addEventListener('click', () => { mapId = state.raid.mapId ?? mapId; go('map'); });
$('#mode').addEventListener('change', async (e) => {
  await api.post('/api/mode', { status: e.target.value });
  await refreshState();
  render();
});
$('#level').addEventListener('change', async (e) => {
  const v = parseInt(e.target.value, 10);
  if (v >= 1 && v <= 100) await api.post('/api/profile', { level: v });
});
$('#faction').addEventListener('change', async (e) => {
  await api.post('/api/profile', { faction: e.target.value || 'none' });
});

// ---------- Now: the next raid, and what you can do right away ----------

function objectivesOn(task, ids) {
  const here = task.objectives.filter((o) => o.mapIds.some((m) => ids.includes(m)));
  return here.length ? here : task.objectives.filter((o) => o.mapIds.length === 0);
}

function objectiveItem(o) {
  const done = o.done >= o.count;
  const count = o.count > 1 ? `<span class="sub">${o.done}/${o.count}</span>` : '';
  const fir = o.foundInRaid ? ' <span class="tag fir">found in raid</span>' : '';
  return `<li class="${done ? 'done' : ''}">${esc(o.text)}${count}${fir}</li>`;
}

/** "87%" from the quest's bar on your Tasks tab, as of your last screenshot of it. */
const pctTag = (t) => (t.percent > 0 ? ` <span class="pct" title="Progress bar on your Tasks tab, from your last screenshot of it">${t.percent}%</span>` : '');

const planCountText = (n) => `${plural(n, 'quest')} ticked for this raid. Unticked ones stay listed and on the map, greyed out.`;

function winBlock(w) {
  return `<div class="win">
    <div class="top"><span class="title">${esc(w.title)}</span>${w.ready ? '<span class="tag ready">ready</span>' : ''}</div>
    <div class="tiles">${w.items.map((i) => tile(i.iconLink, i.bg, `${i.have}/${i.need}`, `${i.name}: you have ${i.have}, it takes ${i.need}${i.uses ? ` (${i.uses})` : ''}`, haveClass(i.have, i.need))).join('')}</div>
    <div class="note">${esc(w.detail)}</div>
  </div>`;
}

// ---------- Arena card (Now page) ----------

const ARENA_STATUS = { InMatch: 'in a match', Loading: 'loading a match', Matching: 'finding a match', Menu: 'in the menus' };

function arenaGoal(g) {
  const count = g.need > 1 ? ` <span class="sub">${g.have}/${g.need}</span>` : '';
  const counts = g.countsNow && !g.done ? ' <span class="tag counts">this match counts</span>' : '';
  return `<li class="${g.done ? 'done' : ''}">${esc(g.text)}${count}${counts}</li>`;
}

function arenaBlock(a, top) {
  const q = a.quests;
  const cur = a.open ? a.current : null;
  const inMatch = cur && a.phase === 'InMatch' && cur.startedAt;
  const status = a.open ? (ARENA_STATUS[a.phase] ?? 'open') : `closed${a.lastActivityAt ? `, last open ${ago(a.lastActivityAt)}` : ''}`;
  const head = cur ? `<h2 class="arena-now">${esc(cur.modeName)}<span class="sub">on</span>${esc(cur.mapName)}${inMatch
    ? `<span class="arena-clock" id="arenaClock">${clock(Date.now() - new Date(cur.startedAt).getTime())}</span><span class="sub">${plural(cur.deaths, 'death')}</span>` : ''}</h2>` : '';

  const running = q?.running ?? [];
  const next = q?.next ?? [];
  const quests = running.length
    ? `<div class="orders">${running.map((t) => `<div class="order"><span class="q">${esc(t.name)}</span><span class="t">${esc(t.trader)}</span>
        <ul>${t.goals.map(arenaGoal).join('')}</ul></div>`).join('')}</div>`
    : next.length ? `<p class="sub">Start in EFT for Arena to count</p><ul class="next-list">${next.map((t) => `<li>${esc(t.name)} <span class="sub">${esc(t.trader)}</span></li>`).join('')}</ul>` : '';

  // Won / lost and kills: only asked for when a running quest needs them.
  const marks = running.some((t) => t.goals.some((g) => (g.kind === 'win' || g.kind === 'kills') && !g.done));
  const d = a.today;
  const today = d.matches ? `<p class="tally">Today <b>${d.matches}</b> ${d.matches === 1 ? 'match' : 'matches'}, <b>${d.minutes}</b> min, <b>${d.deaths}</b> deaths${d.wins + d.losses ? `, won <b>${d.wins}</b> of ${d.wins + d.losses} marked` : ''}${d.kills ? `, <b>${d.kills}</b> kills marked` : ''}. <span class="faint">${d.byMode.map((m) => `${esc(m.mode)} ${m.count}`).join(', ')}</span></p>` : '';
  const time = (iso) => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  const rows = a.recent.slice(0, 6).map((m) => `<tr>
      <td class="faint">${time(m.startedAt)}</td><td>${esc(m.modeName)}</td><td>${esc(m.mapName)}</td>
      <td class="num">${m.minutes} min</td><td class="num">${plural(m.deaths, 'death')}</td><td class="faint">${m.finished ? '' : 'left early'}</td>
      ${marks ? `<td><span class="marks">
        <button class="btn small ${m.result === 'win' ? 'on' : ''}" type="button" data-arena="${esc(m.id)}" data-result="${m.result === 'win' ? '' : 'win'}">Won</button>
        <button class="btn small ${m.result === 'loss' ? 'on' : ''}" type="button" data-arena="${esc(m.id)}" data-result="${m.result === 'loss' ? '' : 'loss'}">Lost</button>
        <input class="kills" type="number" min="0" max="999" placeholder="kills" value="${m.kills ?? ''}" data-arena-kills="${esc(m.id)}" aria-label="Kills in this match"></span></td>` : ''}
    </tr>`).join('');

  return `<section class="arena${top ? ' top' : ''}">
    <p class="kicker">Arena, ${esc(status)}</p>
    ${head}
    ${q ? `<p class="arena-hint">${esc(q.hint)}</p>` : ''}
    ${quests}
    ${today}
    ${rows ? `<table class="arena-matches">${rows}</table>` : ''}
    ${marks ? `<p class="note">Arena's logs don't record wins or kills. Mark them here and they count toward the quests above.</p>` : ''}
  </section>`;
}

function wireArena() {
  for (const b of $$('[data-arena]', main)) {
    b.addEventListener('click', async () => {
      await api.post(`/api/arena/matches/${encodeURIComponent(b.dataset.arena)}`, { result: b.dataset.result });
      renderNow();
    });
  }
  for (const i of $$('[data-arena-kills]', main)) {
    i.addEventListener('change', async () => {
      const v = parseInt(i.value, 10);
      await api.post(`/api/arena/matches/${encodeURIComponent(i.dataset.arenaKills)}`, { kills: Number.isFinite(v) ? v : -1 });
    });
  }
}

async function renderNow() {
  const [plan, feed, arena] = await Promise.all([api.get('/api/plan'), api.get('/api/feed'), api.get('/api/arena').catch(() => null)]);
  const groups = plan.raids.filter((g) => g.mapIds.length);
  const g = groups.find((x) => x.key === nowGroup) ?? groups[0];
  const s = plan.stats;

  let briefing;
  if (!g) {
    briefing = `<p class="kicker">Next raid</p><h1 class="mapname">Anywhere</h1>
      <p class="why">No quest work tied to a map yet. Accept quests in game and they show up here.</p>`;
  } else {
    const isBest = g === groups[0];
    // Ticks are the map's raid plan (shared with the Map page): unticked quests stay listed, greyed out.
    const pick = pickFor(g.mapIds[0]);
    const orders = g.active.map((t) => {
      const list = objectivesOn(t, g.mapIds);
      const on = isPicked(pick, t.id, 'active');
      return `<div class="order ${on ? '' : 'off'}">
        <label class="q"><input type="checkbox" data-plan="${esc(t.id)}" data-status="active" ${on ? 'checked' : ''}> <span data-card="${esc(t.id)}">${esc(t.name)}</span>${pctTag(t)}</label><span class="t">${esc(t.trader)}</span>
        <ul>${list.map(objectiveItem).join('')}</ul>
      </div>`;
    }).join('');
    const startable = g.available.slice(0, 8);
    const planned = g.active.filter((t) => isPicked(pick, t.id, 'active')).length + startable.filter((t) => isPicked(pick, t.id, 'available')).length;
    briefing = `
      <p class="kicker">${isBest ? 'Best next raid' : 'Raid plan'}</p>
      <h1 class="mapname">${esc(g.mapName)}</h1>
      <p class="why"><b>${plural(g.active.length, 'active quest')}</b> with work here${g.available.length ? `, and <b>${g.available.length}</b> more you can pick up for it` : ''}.</p>
      <div class="alt-maps" role="group" aria-label="Other maps">
        ${groups.slice(0, 7).map((x) => `<button type="button" data-group="${esc(x.key)}" aria-pressed="${x === g}">${esc(x.mapName)}<span>${x.active.length + x.available.length}</span></button>`).join('')}
      </div>
      <div class="brief-actions"><button class="btn primary" type="button" id="openMap" data-map="${esc(g.mapIds[0])}">Open ${esc(g.mapName)} map</button>
        <span class="note">It opens by itself when a raid loads.</span></div>
      <p class="plan-count sub" id="planCount">${planCountText(planned)}</p>
      <section class="now-setup" id="nowSetup" hidden></section>
      <div class="orders">${orders || '<p class="note" style="padding:10px 0">None of your active quests need this map. These are quests you can start for it:</p>'}</div>
      ${startable.length ? `<div class="startable"><p class="sub">Can start for ${esc(g.mapName)}</p>
        <ul class="next-list">${startable.map((t) => {
          const on = isPicked(pick, t.id, 'available');
          return `<li class="${on ? '' : 'off'}"><label><input type="checkbox" data-plan="${esc(t.id)}" data-status="available" ${on ? 'checked' : ''}>
            <span class="names" data-card="${esc(t.id)}">${esc(t.name)}</span> <span class="sub">${esc(t.trader)}${t.minLevel > 1 ? `, level ${t.minLevel}` : ''}</span></label></li>`;
        }).join('')}</ul></div>` : ''}
`;
  }

  const tally = `<p class="tally"><b>${s.active}</b> active, <b>${s.available}</b> you can start, <b>${s.completed}</b> done${s.inferred ? ` (${s.inferred} worked out from later quests)` : ''}, Kappa <b>${s.kappaDone}</b> of ${s.kappaTotal}.</p>`;

  const setup = plan.warnings.length
    ? `<div class="setup">${plan.warnings.map((w) => `<p>${esc(w)}</p>`).join('')}${plan.warnings.some((w) => w.includes('Hideout')) ? '<a href="#hideout">Open Hideout</a> ' : ''}${plan.warnings.some((w) => !w.includes('Hideout')) ? '<a href="#profile">Open profile</a>' : ''}</div>` : '';

  const since = Date.now() - 48 * 3600 * 1000;
  const rewards = feed.filter((f) => f.kind === 'reward' && new Date(f.at).getTime() > since).slice(0, 4);
  const rewardBlock = rewards.length ? `<section><h2 class="h">Rewards to collect<small>from the last 48 hours</small></h2>
    ${rewards.map((r) => `<div class="reward">${esc(r.text)} <span class="faint">${ago(r.at)}</span></div>`).join('')}</section>` : '';

  let wins;
  if (plan.stash) {
    const list = [...plan.stash.handIn.slice(0, 4), ...plan.stash.build.slice(0, 3)];
    wins = `<section><h2 class="h">Quick wins<small>from your stash, ${ago(plan.stash.scannedAt)}</small></h2>
      ${list.length ? list.map(winBlock).join('') : '<p class="note">Nothing in the last scan covers a hand-in or an upgrade yet.</p>'}
      <a href="#stash">Open stash</a></section>`;
  } else {
    wins = `<section><h2 class="h">Quick wins</h2><div class="cta">
      <p>Scan your stash to see which quests you can hand in and what to sell.</p>
      <p class="note">In game, open your stash and press ${shotKey()}. Scroll about half a screen and press it again.</p>
    </div></section>`;
  }

  const keep = plan.items.slice(0, 12);
  const keepBlock = keep.length ? `<section><h2 class="h">Keep from raids</h2>
    <div class="tiles" style="display:flex;flex-wrap:wrap;gap:6px">${keep.map((i) => tile(i.iconLink, i.bg, plan.stash ? `${i.have}/${i.count}` : i.count,
      `${i.alternatives.length ? 'Any of: ' + i.alternatives.join(', ') : i.name}${i.foundInRaid ? ' (found in raid)' : ''}: for ${i.for.join(', ')}`,
      plan.stash ? haveClass(i.have, i.count) : '')).join('')}</div>
    <p class="note">Hover an item for what it's for. Hideout and next quests included.</p></section>` : '';

  const next = plan.available.slice(0, 6);
  const nextBlock = next.length ? `<section><h2 class="h">Start next</h2><ul class="next-list">
    ${next.map((t) => `<li><span data-card="${esc(t.id)}">${esc(t.name)}</span> <span class="sub">${esc(t.trader)}</span>${t.why.length ? `<div class="why">${esc(t.why.join(', '))}</div>` : ''}</li>`).join('')}
    </ul></section>` : '';

  // Arena: on top while it's open, in the side column if you played today.
  const showArena = arena && (arena.open || arena.today.matches > 0);
  const arenaTop = showArena && arena.open ? arenaBlock(arena, true) : '';
  const arenaSide = showArena && !arena.open ? arenaBlock(arena, false) : '';

  main.innerHTML = `<div class="now">
    <div class="briefing">${arenaTop}${briefing}${tally}</div>
    <aside class="side">${arenaSide}${setup}${rewardBlock}${wins}${nextBlock}${keepBlock}</aside>
  </div>`;

  wireArena();
  for (const b of $$('[data-group]', main)) b.addEventListener('click', () => { nowGroup = b.dataset.group; renderNow(); });
  for (const c of $$('input[data-plan]', main)) {
    c.addEventListener('change', () => {
      for (const id of g.mapIds) setPicked(pickFor(id), c.dataset.plan, c.dataset.status, c.checked);
      saveRoute();
      c.closest('.order, li')?.classList.toggle('off', !c.checked);
      $('#planCount').textContent = planCountText($$('input[data-plan]:checked', main).length);
      drawNowSetup(g);
    });
  }
  $('#openMap')?.addEventListener('click', (e) => { mapId = e.currentTarget.dataset.map; go('map'); });
  if (g) drawNowSetup(g);
}

// What to bring for the ticked quests on the briefing's map (the same list as the Map page's rail).
let nowSetupKey = null;
async function drawNowSetup(g) {
  const ids = [...new Set($$('input[data-plan]:checked', main).map((c) => c.dataset.plan))].sort();
  const key = `${g.mapIds[0]}|${ids.join(',')}`;
  nowSetupKey = key;
  let s = null;
  if (ids.length) {
    try { s = await api.get(`/api/setup?map=${encodeURIComponent(g.mapIds[0])}&tasks=${ids.map(encodeURIComponent).join(',')}`); } catch { s = null; }
  }
  const box = $('#nowSetup');
  if (nowSetupKey !== key || !box) return;
  const html = loadoutHtml(s);
  box.hidden = !html;
  box.innerHTML = html;
}

// ---------- Map list (the Map page itself is in map.js) ----------

async function loadMaps() {
  try {
    maps = await api.get('/api/maps');
    mapNames = Object.fromEntries(maps.map((m) => [m.id, m.name]));
  } catch {
    maps = [];
  }
}

// ---------- Stash ----------

let addTimer = null;

async function renderStash() {
  const [plan, meta, locks] = await Promise.all([api.get('/api/plan'), api.get('/api/stash'), api.get('/api/keep')]);
  const sp = plan.stash;
  const scan = state.stash;
  const repeats = meta.pages.reduce((n, p) => n + (p.repeats || 0), 0);

  let status;
  if (scan.status === 'reading') status = `<span class="warn-text">Reading ${esc(scan.file)}…</span>`;
  else if (sp) status = `Scanned ${ago(sp.scannedAt)} from ${plural(sp.pages, 'screenshot')}${repeats ? `<span class="sub">, ${repeats} repeats skipped</span>` : ''}`;
  else status = 'Not scanned yet';

  const head = `<div class="stash-head">
    <div>
      <h1 class="h" style="font-size:var(--s4)">Stash</h1>
      <div class="status-line">${status}</div>
      ${scan.status === 'error' && scan.error ? `<p class="bad-text">${esc(scan.error)}</p>` : ''}
    </div>
    <details class="how" ${sp ? '' : 'open'}><summary>How to scan a big stash</summary>
      <ol>
        <li>Open your stash in a menu and press ${shotKey()} (Tarkov's screenshot key; change it in Settings, Controls, Screenshot).</li>
        <li>Scroll and press it again. Overlapping screenshots are fine: items seen twice are counted once.</li>
        <li>For what's inside cases, backpacks and rigs: double-click them so their windows open (several at once is fine,
          drag them apart so they don't cover each other), then press ${shotKey()}. Windows you leave open aren't counted twice.</li>
        <li>Your character screen (gear you're wearing) works the same way.</li>
      </ol>
      <p class="note">After a raid, just screenshot the part of your stash that changed: it only updates what that screenshot shows
      (items gone from those spots come off, new ones go on, the rest of your stash stays). Screenshotting most of your stash again in one go
      starts a fresh scan. In a raid, screenshots only mark your spot on the map.
      RaidDesk reads the name printed on each icon, so items whose name is hidden under another window are missed.</p>
      ${sp ? '<button class="btn small" type="button" id="rescan" title="Read the same screenshots again with the latest recognition">Read these screenshots again</button> <button class="btn small quiet" type="button" id="clearScan">Clear scan</button>' : ''}
    </details>
  </div>`;

  if (!sp) {
    main.innerHTML = `<div class="page">${head}${lockBlock(locks)}${addBlock()}</div>`;
    wireStashCommon();
    return;
  }

  const sell = sp.rows.filter((r) => r.bucket === 'sell' && r.sellPrice > 0 && r.spare > 0).slice(0, 10);
  const cols = `<div class="cols3">
    <section><h2 class="h">Hand in</h2>${sp.handIn.slice(0, 6).map(winBlock).join('') || '<p class="note">Nothing in this scan matches a quest hand-in.</p>'}</section>
    <section><h2 class="h">Build</h2>${sp.build.slice(0, 5).map(winBlock).join('') || '<p class="note">No Hideout upgrade is covered yet.</p>'}</section>
    <section><h2 class="h">Sell<small>${rub(sp.sellTotal)} not needed or locked</small></h2>
      ${sell.map((r) => `<div class="sell-row">${tile(r.iconLink, r.bg, r.spare > 1 ? r.spare : '', r.name, 'short')}
        <span class="grow">${esc(r.name)}<div class="sub">${esc(r.sellTo)}${r.keep ? `, keeping ${r.keep}` : ''}</div></span>
        <span class="price">${rub(r.sellPrice * r.spare)}</span>
        <button class="lock" type="button" data-lock="${esc(r.itemId)}" data-keep="${r.count}" title="Lock: keep these, never suggest selling them" aria-label="Lock ${esc(r.name)}">${LOCK_ICON}</button></div>`).join('') || '<p class="note">Everything you have is needed or locked.</p>'}
      <p class="note">Prices are tarkov.dev's 24-hour flea average or the best trader offer.</p>
    </section>
  </div>`;

  const groups = [
    ['now', 'Needed now', 'for an active or startable quest, or your next Hideout level'],
    ['later', 'Needed later', 'for locked quests, later Hideout levels or your chosen ending'],
    ['keep', 'Locked', 'you keep these whatever RaidDesk says'],
    ['sell', 'Not needed', 'safe to sell'],
  ];
  const pick = stashFilter.bucket;
  const rows = groups.filter(([b]) => pick === 'all' || pick === b).map(([b, label, hint]) => {
    const list = sp.rows.filter((r) => r.bucket === b);
    if (!list.length) return '';
    return `<tr class="group"><td colspan="6">${label} <span class="faint">${hint}</span></td></tr>` + list.map((r) => `<tr>
      <td style="width:56px">${tile(r.iconLink, r.bg, '', r.name, 'short')}</td>
      <td>${esc(r.name)}<div class="sub">${esc(r.for.join(', '))}</div></td>
      <td><span class="stepper"><button type="button" data-item="${esc(r.itemId)}" data-v="${r.count - 1}" aria-label="One less">−</button><span>${r.count}</span><button type="button" data-item="${esc(r.itemId)}" data-v="${r.count + 1}" aria-label="One more">+</button></span></td>
      <td class="num">${r.needNow ? `<span class="${r.count >= r.needNow ? 'ok-text' : 'warn-text'}">${r.needNow} now</span>` : ''}${r.needLater ? ` <span class="sub">${r.needLater} later</span>` : ''}</td>
      <td class="num">${r.sellPrice ? rub(r.sellPrice) : ''}<div class="sub">${esc(r.sellTo)}</div></td>
      <td style="width:40px"><button class="lock ${r.keep ? 'on' : ''}" type="button" data-lock="${esc(r.itemId)}" data-keep="${r.keep ? 0 : r.count}"
        title="${r.keep ? 'Unlock' : 'Lock: keep these, never suggest selling them'}" aria-pressed="${!!r.keep}" aria-label="${r.keep ? 'Unlock' : 'Lock'} ${esc(r.name)}">${LOCK_ICON}</button></td>
    </tr>`).join('');
  }).join('');

  const unread = meta.unreadSample.length
    ? `<p class="note">Words read but not matched to an item: ${esc(meta.unreadSample.slice(0, 25).join(', '))}. If an item is missing, add it below.</p>` : '';

  main.innerHTML = `<div class="page">${head}${cols}
    <h2 class="h">Everything scanned<small>${plural(sp.rows.length, 'kind')} of item</small></h2>
    <div class="inv-tools">
      <div class="seg" role="group" aria-label="Show">${[['all', 'All'], ['now', 'Needed now'], ['later', 'Needed later'], ['keep', 'Locked'], ['sell', 'Not needed']]
        .map(([v, l]) => `<button type="button" data-bucket="${v}" aria-pressed="${pick === v}">${l}</button>`).join('')}</div>
    </div>
    <table class="inv"><thead><tr><th></th><th>Item</th><th>You have</th><th class="num">Needed</th><th class="num">Sells for</th><th></th></tr></thead><tbody>${rows}</tbody></table>
    ${unread}
    ${lockBlock(locks)}
    ${addBlock()}
  </div>`;

  for (const b of $$('[data-bucket]', main)) b.addEventListener('click', () => { stashFilter.bucket = b.dataset.bucket; renderStash(); });
  for (const b of $$('button[data-item]', main)) {
    b.addEventListener('click', () => api.post(`/api/stash/items/${b.dataset.item}`, { value: Math.max(0, parseInt(b.dataset.v, 10)) }));
  }
  wireStashCommon();
}

const LOCK_ICON = '<svg viewBox="0 0 16 16" width="15" height="15" aria-hidden="true"><path d="M4.5 7V5a3.5 3.5 0 0 1 7 0v2" fill="none" stroke="currentColor" stroke-width="1.6"/><rect x="3" y="7" width="10" height="7.5" rx="1.2" fill="currentColor"/></svg>';

function wireStashCommon() {
  for (const b of $$('button[data-lock]', main)) {
    b.addEventListener('click', () => api.post(`/api/keep/${b.dataset.lock}`, { value: Math.max(0, parseInt(b.dataset.keep, 10) || 0) }));
  }
  for (const b of $$('button[data-keepv]', main)) {
    b.addEventListener('click', () => api.post(`/api/keep/${b.dataset.keepid}`, { value: Math.max(0, parseInt(b.dataset.keepv, 10)) }));
  }
  $('#clearScan')?.addEventListener('click', clearScan);
  $('#rescan')?.addEventListener('click', async () => {
    const r = await api.post('/api/stash/rescan');
    if (!r.ok) alert((await r.json().catch(() => ({}))).error ?? "Couldn't read the screenshots again.");
  });
  wireAdd();
}

/** Items you've locked: kept whatever happens, never offered for sale or for "any of" hand-ins. */
function lockBlock(locks) {
  return `<section class="locks"><h2 class="h">Locked items<small>kept no matter what; never suggested for selling or hand-ins</small></h2>
    ${locks.length ? `<div class="lock-grid">${locks.map((l) => `<div class="lock-item">
      ${tile(l.iconLink, l.bg, '', l.name, 'short')}
      <span class="grow">${esc(l.name)}<div class="sub">${state.stash.scannedAt ? `you have ${l.have}` : 'not scanned'}</div></span>
      <span class="stepper"><button type="button" data-keepid="${esc(l.id)}" data-keepv="${l.keep - 1}" aria-label="Keep one less">−</button><span title="How many to keep">${l.keep >= 999999 ? 'all' : l.keep}</span><button type="button" data-keepid="${esc(l.id)}" data-keepv="${l.keep + 1}" aria-label="Keep one more">+</button></span>
      <button class="btn small quiet" type="button" data-keepid="${esc(l.id)}" data-keepv="0">Unlock</button>
    </div>`).join('')}</div>` : '<p class="note">Nothing locked. Use the lock next to an item, or find one below.</p>'}
  </section>`;
}

function addBlock() {
  return `<div style="margin-top:22px"><h2 class="h">Add or lock an item by hand</h2>
    <div class="inv-tools"><input class="search" id="addSearch" type="search" placeholder="Type an item name, e.g. Salewa" value="${esc(stashFilter.add)}" autocomplete="off"></div>
    <div class="add-results" id="addResults"></div></div>`;
}

function wireAdd() {
  const box = $('#addSearch');
  if (!box) return;
  const run = async () => {
    const q = box.value.trim();
    stashFilter.add = q;
    const out = $('#addResults');
    if (q.length < 2) { out.innerHTML = ''; return; }
    const items = await api.get(`/api/items/search?q=${encodeURIComponent(q)}`);
    out.innerHTML = items.map((i) => `<div class="add-row">${tile(i.iconLink, i.bg, '', i.name, 'short')}<span class="grow">${esc(i.name)}</span>
      <button class="btn small" type="button" data-add="${esc(i.id)}">+1 in stash</button>
      <button class="btn small" type="button" data-addlock="${esc(i.id)}">${LOCK_ICON} Lock 1</button></div>`).join('')
      || '<p class="note">No item by that name.</p>';
    for (const b of $$('[data-add]', out)) {
      b.addEventListener('click', async () => {
        const plan = await api.get('/api/plan');
        const have = plan.stash?.rows.find((r) => r.itemId === b.dataset.add)?.count ?? 0;
        await api.post(`/api/stash/items/${b.dataset.add}`, { value: have + 1 });
      });
    }
    for (const b of $$('[data-addlock]', out)) {
      b.addEventListener('click', async () => {
        const locks = await api.get('/api/keep');
        const cur = locks.find((l) => l.id === b.dataset.addlock)?.keep ?? 0;
        await api.post(`/api/keep/${b.dataset.addlock}`, { value: cur + 1 });
      });
    }
  };
  box.addEventListener('input', () => { clearTimeout(addTimer); addTimer = setTimeout(run, 250); });
  if (stashFilter.add) run();
}

async function clearScan() {
  if (confirm('Clear the stash scan? Your quests and settings stay as they are.')) await api.post('/api/stash/clear');
}

// ---------- Quests ----------

const STATE_LABEL = { active: 'Active', available: 'Can start', locked: 'Locked', completed: 'Done', failed: 'Failed' };

async function renderQuests() {
  const tasks = await api.get('/api/tasks');
  if (!maps.length) await loadMaps();
  const traders = [...new Set(tasks.map((t) => t.trader))].sort();
  const f = questFilter;
  const text = f.text.toLowerCase();
  const list = tasks.filter((t) =>
    (!text || t.name.toLowerCase().includes(text)) &&
    (!f.trader || t.trader === f.trader) &&
    (!f.kappa || t.kappa) &&
    (f.status === 'all' || (f.status === 'actionable' ? ['active', 'available'].includes(t.status) : t.status === f.status)));
  const order = { active: 0, available: 1, locked: 2, failed: 3, completed: 4 };
  list.sort((a, b) => order[a.status] - order[b.status] || b.score - a.score);

  main.innerHTML = `<div class="page">
    <div class="toolbar">
      <input class="search" type="search" id="qText" placeholder="Find a quest" value="${esc(f.text)}">
      <div class="seg" role="group" aria-label="Status">${[['actionable', 'Active and startable'], ['active', 'Active'], ['available', 'Can start'], ['locked', 'Locked'], ['completed', 'Done'], ['all', 'All']]
        .map(([v, l]) => `<button type="button" data-status="${v}" aria-pressed="${f.status === v}">${l}</button>`).join('')}</div>
      <select id="qTrader" aria-label="Trader"><option value="">All traders</option>${traders.map((t) => `<option ${f.trader === t ? 'selected' : ''}>${esc(t)}</option>`).join('')}</select>
      <label><input type="checkbox" id="qKappa" ${f.kappa ? 'checked' : ''}> Kappa only</label>
      <span class="sub">${plural(list.length, 'quest')}. The game's logs keep these up to date. To catch up, press ${shotKey()} on each page of your Tasks tab in game. The buttons are for corrections.</span>
    </div>
    ${sweepNote()}
    <div id="qList">${list.slice(0, 300).map(questRow).join('') || '<p class="note">No quests match.</p>'}</div>
  </div>`;

  const box = $('#qText');
  box.addEventListener('input', (e) => { f.text = e.target.value; clearTimeout(questTimer); questTimer = setTimeout(renderQuests, 250); });
  if (f.text) { box.focus(); box.setSelectionRange(f.text.length, f.text.length); }
  for (const b of $$('[data-status]', main)) b.addEventListener('click', () => { f.status = b.dataset.status; renderQuests(); });
  $('#qTrader').addEventListener('change', (e) => { f.trader = e.target.value; renderQuests(); });
  $('#qKappa').addEventListener('change', (e) => { f.kappa = e.target.checked; renderQuests(); });
  for (const b of $$('[data-sweep]', main)) {
    b.addEventListener('click', async () => {
      const undo = b.dataset.sweep === 'undo';
      if (undo && !confirm('Undo every quest marked finished from your Tasks screenshots?')) return;
      const r = await api.post(undo ? '/api/tasks/sweep/undo' : '/api/tasks/sweep');
      if (!r.ok) alert((await r.json().catch(() => ({}))).error ?? 'That didn\'t work.');
      await refreshState();
      renderQuests();
    });
  }
  wireQuestRows();
}
let questTimer = null;

// Finished quests worked out from a full set of Tasks screenshots (the Tasks tab only lists running quests).
function sweepNote() {
  const sw = state.sweep ?? {};
  if (sw.at) {
    return `<p class="note sweep">${plural(sw.count, 'quest')} marked done* from your Tasks screenshots ${ago(sw.at)}: they're unlocked for you but weren't on your Tasks tab.
      Wrong one? Press Reset on it.
      <button class="btn small quiet" type="button" data-sweep="again">Work it out again</button>
      <button class="btn small quiet" type="button" data-sweep="undo">Undo all</button></p>`;
  }
  if (sw.seen >= 10) {
    return `<p class="note sweep">Your Tasks screenshots show ${plural(sw.seen, 'running quest')}. Quests that are unlocked for you but not among them are most likely finished.
      <button class="btn small" type="button" data-sweep="run">Mark those done</button></p>`;
  }
  return '';
}

function questRow(t) {
  const mapList = [...new Set(t.mapIds.map((id) => mapNames[id]).filter(Boolean))];
  // Long map lists ("any location" kill quests) say how many; the full list is in the hover card.
  const where = mapList.length > 3 ? `${mapList.slice(0, 2).join(', ')} +${mapList.length - 2} maps` : mapList.join(', ');
  const meta = [t.trader, t.minLevel > 1 ? `level ${t.minLevel}` : '', where].filter(Boolean).join(', ');
  const inferred = t.source === 'inferred';
  const label = STATE_LABEL[t.status] + (inferred || t.source === 'sweep' ? '*' : '');
  const why = inferred ? 'Worked out: a later quest you have needs this one done.'
    : t.source === 'sweep' ? "Worked out from your Tasks screenshots: unlocked for you but not on your Tasks tab. Press Reset if you haven't done it."
    : t.source === 'screenshot' ? 'Seen on your Tasks tab.'
    : t.source ? 'From ' + esc(t.source) : '';
  return `<div class="qrow ${openQuests.has(t.id) ? 'open' : ''}" data-id="${esc(t.id)}">
    <div class="head" role="button" tabindex="0" aria-expanded="${openQuests.has(t.id)}">
      <span class="state ${t.status}" title="${why}">${label}</span>
      <span style="min-width:0">${t.kappa ? '<span class="tag quest">Kappa</span> ' : ''}<span class="name" data-card="${esc(t.id)}">${esc(t.name)}</span>${pctTag(t)}<span class="meta">${esc(meta)}</span></span>
      <span class="acts">
        ${t.status !== 'active' ? '<button class="btn small quiet" type="button" data-set="active">Started</button>' : ''}
        ${t.status !== 'completed' ? '<button class="btn small quiet" type="button" data-set="completed">Done</button>' : ''}
        ${t.status !== 'failed' && t.status !== 'completed' ? '<button class="btn small quiet" type="button" data-set="failed">Failed</button>' : ''}
        ${['active', 'completed', 'failed'].includes(t.status) && !inferred ? '<button class="btn small quiet" type="button" data-set="none" title="Forget what was recorded for this quest">Reset</button>' : ''}
      </span>
    </div>
    <div class="body">
      <div class="reasons">
        ${t.blockers.length ? `<span class="bad-text">Needs ${esc(t.blockers.join(', '))}</span>` : ''}
        ${t.notes.length ? `<span class="warn-text">${esc(t.notes.join('. '))}</span>` : ''}
        ${t.why.length ? `<span class="muted">Worth it: ${esc(t.why.join(', '))}</span>` : ''}
      </div>
      ${t.objectives.map((o) => `<div class="obj ${o.done >= o.count ? 'done' : ''}">
        ${o.count > 1
          ? `<span class="stepper"><button type="button" data-obj="${esc(o.id)}" data-v="${o.done - 1}" data-count="${o.count}" aria-label="One less">−</button><span>${o.done}/${o.count}</span><button type="button" data-obj="${esc(o.id)}" data-v="${o.done + 1}" data-count="${o.count}" aria-label="One more">+</button></span>`
          : `<input type="checkbox" data-obj="${esc(o.id)}" data-v="${o.done >= 1 ? 0 : 1}" data-count="1" ${o.done >= 1 ? 'checked' : ''} aria-label="Done">`}
        <span class="text">${esc(o.text)}${o.optional ? ' <span class="faint">optional</span>' : ''}${o.foundInRaid ? ' <span class="tag fir">found in raid</span>' : ''}${o.items.length > 1 ? `<span class="sub"> ${esc(o.items.join(', '))}</span>` : ''}</span>
      </div>`).join('')}
      ${t.wikiLink ? `<p class="note"><a href="${esc(t.wikiLink)}" target="_blank" rel="noopener">Open the wiki page</a></p>` : ''}
    </div>
  </div>`;
}

function wireQuestRows() {
  for (const row of $$('.qrow', main)) {
    const id = row.dataset.id;
    const head = $('.head', row);
    const toggle = () => {
      row.classList.toggle('open');
      const open = row.classList.contains('open');
      head.setAttribute('aria-expanded', open);
      if (open) openQuests.add(id); else openQuests.delete(id);
    };
    head.addEventListener('click', (e) => { if (!e.target.closest('button')) toggle(); });
    head.addEventListener('keydown', (e) => { if ((e.key === 'Enter' || e.key === ' ') && e.target === head) { e.preventDefault(); toggle(); } });
    for (const b of $$('button[data-set]', row)) b.addEventListener('click', () => api.post(`/api/tasks/${id}`, { status: b.dataset.set }));
    for (const b of $$('[data-obj]', row)) {
      b.addEventListener(b.tagName === 'INPUT' ? 'change' : 'click', () => {
        const v = Math.max(0, Math.min(parseInt(b.dataset.count, 10), parseInt(b.dataset.v, 10)));
        api.post(`/api/objectives/${b.dataset.obj}`, { value: v });
      });
    }
  }
}

// ---------- Profile ----------

async function renderProfile() {
  const [traders, feed, raids] = await Promise.all([
    api.get('/api/traders'), api.get('/api/feed'), api.get('/api/raids'),
  ]);
  const s = state;
  const floorNote = s.level && s.levelFloor > s.level
    ? `RaidDesk uses the level you typed. ${esc(s.levelBecause ?? 'A quest you have')} is listed at level ${s.levelFloor}, but quest data is sometimes wrong.`
    : s.levelFloor > 1
      ? `The game doesn't log your level. ${esc(s.levelBecause ?? 'A quest you have')} needs level ${s.levelFloor}, so you're at least that.`
      : "The game doesn't log your level, so type it in.";
  const check = (ok, text) => `<li class="${ok ? '' : 'no'}">${text}</li>`;

  main.innerHTML = `<div class="page profile">
    <div>
      <section><h2 class="h">You</h2>
        <div class="big-inputs">
          <label>Level<input id="pLevel" type="number" min="1" max="100" value="${s.level ?? ''}" placeholder="${s.levelFloor > 1 ? '≥' + s.levelFloor : '?'}"></label>
          <label>Faction<select id="pFaction"><option value="">Not set</option><option ${s.faction === 'USEC' ? 'selected' : ''}>USEC</option><option ${s.faction === 'BEAR' ? 'selected' : ''}>BEAR</option></select></label>
          <label>Mode<span style="font-size:var(--s3);color:var(--bone)">${esc(s.modeLabel)}</span><span class="sub">${s.modeSource === 'log' ? 'from the game' : 'chosen here'}</span></label>
        </div>
        <p class="note">${floorNote}</p>
      </section>
      <section><h2 class="h">Traders<small>loyalty level</small></h2>
        <div class="grid-list">${traders.map((t) => `<div class="cell"><span>${esc(t.name)}${t.floor > 1 && !t.level ? `<div class="sub">at least LL${t.floor} from your quests</div>` : ''}</span>
          <select data-trader="${esc(t.id)}" aria-label="${esc(t.name)} loyalty level">
            <option value="0" ${!t.level ? 'selected' : ''}>${t.floor > 1 ? 'LL' + t.floor + '+' : 'Not set'}</option>
            ${t.levels.map((l) => `<option value="${l.level}" ${t.level === l.level ? 'selected' : ''}>LL${l.level}</option>`).join('')}
          </select></div>`).join('')}</div>
      </section>
      <p class="note">Hideout levels are set on the <a href="#hideout">Hideout</a> page.</p>
    </div>
    <div>
      <section><h2 class="h">Activity</h2>
        <div class="feed">${feed.slice(0, 40).map((f) => `<div class="line"><span class="grow">${esc(f.text)}</span><span class="when">${ago(f.at)}</span></div>`).join('') || '<p class="note">Nothing yet.</p>'}</div>
      </section>
      <section><h2 class="h">Raids</h2>
        <div class="feed">${raids.slice(0, 15).map((r) => `<div class="line"><span class="grow">${esc(r.mapName ?? '?')}</span><span class="sub">${r.startedAt && r.endedAt ? clock(new Date(r.endedAt) - new Date(r.startedAt)) : ''}</span><span class="when">${ago(r.endedAt)}</span></div>`).join('') || '<p class="note">No raids recorded yet.</p>'}</div>
      </section>
      <section><h2 class="h">Options</h2>
        <p><label><input type="checkbox" id="autoSwitch" ${s.settings.autoSwitchViews ? 'checked' : ''}> Show the map when a raid loads, and go back to Now after</label></p>
        <p><label><input type="checkbox" id="itemCheck" ${s.settings.itemCheck !== false ? 'checked' : ''}> Item check: hold <kbd>Shift</kbd> and click an item in Tarkov to see its value and what needs it</label> <span class="note">reads the screen around the mouse; Tarkov must run borderless or windowed</span></p>
        <p><label>Turn your map marker by <input id="heading" type="number" step="90" value="${s.settings.headingOffset ?? 0}" style="width:70px"> degrees</label> <span class="note">if it points the wrong way</span></p>
      </section>
      <section><h2 class="h">How it works</h2>
        <ul class="checks">
          ${check(!!s.logsFolder, s.logsFolder ? `Reading the game's logs in ${esc(s.logsFolder)}` : 'Game logs not found yet; they appear when you launch Tarkov')}
          ${check(!!s.screenshotsFolder, s.screenshotsFolder ? `Watching screenshots in ${esc(s.screenshotsFolder)}` : 'No screenshots folder yet; it appears with your first screenshot')}
          ${check(['fresh', 'cached'].includes(s.data.status), `Game data from tarkov.dev, ${ago(s.data.fetchedAt)}`)}
        </ul>
        <ul class="plain">
          <li>Quests you accept, hand in or fail, raids and the game mode come from the game's own log files.</li>
          <li>Screenshots you take in a raid put you on the map; ones in menus are read as stash scans with Windows' text recognition.</li>
          <li>Nothing touches the game: no memory reading, no input, no overlay. Only public game data, item pictures and map pictures are downloaded from tarkov.dev.</li>
          <li>Your data is saved in ${esc(s.dataFolder)}.</li>
        </ul>
      </section>
    </div>
  </div>`;

  $('#pLevel').addEventListener('change', async (e) => {
    const v = parseInt(e.target.value, 10);
    await api.post('/api/profile', { level: v >= 1 && v <= 100 ? v : null });
  });
  $('#pFaction').addEventListener('change', (e) => api.post('/api/profile', { faction: e.target.value || 'none' }));
  for (const sel of $$('select[data-trader]', main)) sel.addEventListener('change', () => api.post(`/api/traders/${sel.dataset.trader}`, { value: parseInt(sel.value, 10) }));
  $('#autoSwitch').addEventListener('change', (e) => api.post('/api/settings', { autoSwitchViews: e.target.checked }));
  $('#itemCheck').addEventListener('change', (e) => api.post('/api/settings', { itemCheck: e.target.checked }));
  $('#heading').addEventListener('change', (e) => api.post('/api/settings', { headingOffset: parseFloat(e.target.value) || 0 }));
}

// ---------- live updates ----------

let renderTimer = null;
function scheduleRender(views) {
  if (views && !views.includes(view)) return;
  clearTimeout(renderTimer);
  renderTimer = setTimeout(() => {
    // Don't rebuild the page under you while you're typing in it.
    const typing = document.activeElement && main.contains(document.activeElement) && ['INPUT', 'SELECT'].includes(document.activeElement.tagName);
    if (typing) { scheduleRender(views); return; }
    render();
  }, 300);
}

function connect() {
  const es = new EventSource('/api/events');
  es.addEventListener('state', async () => { await refreshState(); scheduleRender(['profile', 'stash']); });
  es.addEventListener('raid', async () => { await refreshState(); scheduleRender(['map', 'now']); });
  es.addEventListener('arena', async () => { await refreshState(); scheduleRender(['now']); });
  es.addEventListener('position', async () => { await refreshState(); spotToast(); onPosition(); });
  es.addEventListener('progress', async () => { forgetCards(); await refreshState(); scheduleRender(['now', 'stash', 'hideout', 'quests', 'story', 'profile', 'map', 'items']); });
  es.addEventListener('stash', async () => { await refreshState(); scheduleRender(['now', 'stash', 'hideout', 'story', 'items']); });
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

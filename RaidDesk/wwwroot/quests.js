'use strict';

// ---------- Quests: a list grouped by map or trader, what's almost done first, and a panel for the one you pick ----------

const STATE_LABEL = { active: 'Active', available: 'Can start', locked: 'Locked', completed: 'Done', failed: 'Failed' };
const questFilter = { text: '', status: 'active', group: localStorage.getItem('rd.questGroup') ?? 'map', kappa: false };
let questList = [];      // last /api/tasks
let questTimer = null;

const openWork = (t) => t.objectives.filter((o) => !o.optional && o.done < o.count);

/** How far along a quest is, 0 to 100: its bar on your Tasks tab, or its objectives if those say more. */
function questProgress(t) {
  if (t.status === 'completed') return 100;
  const need = t.objectives.filter((o) => !o.optional);
  const own = need.length ? (need.reduce((n, o) => n + Math.min(o.done, o.count) / Math.max(1, o.count), 0) / need.length) * 100 : 0;
  return Math.floor(Math.max(own, t.percent ?? 0));
}

const almostDone = (t) => t.status === 'active' && (questProgress(t) >= 60
  || (openWork(t).length === 1 && t.objectives.some((o) => !o.optional && o.done >= o.count)));

// Two versions of one place count as one map here.
const SAME_PLACE = { 'Night Factory': 'Factory', 'Ground Zero 21+': 'Ground Zero', 'Ground Zero Tutorial': 'Ground Zero', 'The Lab (Dark)': 'The Lab' };

function questGroupOf(t) {
  if (questFilter.group === 'trader') return t.trader;
  const open = openWork(t);
  if (open.length && open.every((o) => AT_TRADER.includes(o.type))) return 'Hand in or build';
  const names = [...new Set(t.mapIds.map((id) => mapNames[id]).filter(Boolean).map((n) => SAME_PLACE[n] ?? n))];
  return names.length === 1 ? names[0] : names.length ? 'Several maps' : 'Any map';
}

function questLine(t) {
  const p = questProgress(t);
  const inferred = t.source === 'inferred' || t.source === 'sweep';
  const open = openWork(t).length;
  const meta = [questFilter.group === 'trader' ? '' : t.trader, t.status === 'locked' && t.blockers.length ? `needs ${t.blockers[0]}` : '',
    t.status === 'active' && open ? `${plural(open, 'objective')} left` : ''].filter(Boolean).join(' · ');
  return `<button type="button" class="qline ${t.status} ${sub === t.id ? 'on' : ''}" data-quest="${esc(t.id)}" aria-pressed="${sub === t.id}">
    <span class="ql-name">${esc(t.name)}${t.kappa ? ' <span class="tag quest">Kappa</span>' : ''}</span>
    <span class="ql-meta">${esc(meta)}</span>
    ${t.status === 'active' ? `<span class="bar-mini"><i style="width:${p}%"></i></span><span class="ql-pct">${p}%</span>`
      : `<span class="state ${t.status}">${STATE_LABEL[t.status]}${inferred ? '*' : ''}</span>`}
  </button>`;
}

function questListHtml() {
  const f = questFilter;
  const text = f.text.toLowerCase();
  const list = questList.filter((t) => (!text || t.name.toLowerCase().includes(text) || t.trader.toLowerCase().includes(text))
    && (!f.kappa || t.kappa) && (f.status === 'all' || t.status === f.status));
  const rank = { active: 0, available: 1, locked: 2, failed: 3, completed: 4 };
  const sort = (a, b) => rank[a.status] - rank[b.status] || questProgress(b) - questProgress(a) || b.score - a.score || a.name.localeCompare(b.name);
  const almost = list.filter(almostDone).sort(sort);
  const groups = new Map();
  for (const t of list) {
    if (almost.includes(t)) continue;
    const g = questGroupOf(t);
    if (!groups.has(g)) groups.set(g, []);
    groups.get(g).push(t);
  }
  const last = ['Several maps', 'Any map', 'Hand in or build'];
  const names = [...groups.keys()].sort((a, b) => last.indexOf(a) - last.indexOf(b) || groups.get(b).length - groups.get(a).length || a.localeCompare(b));
  const block = (name, items) => `<section class="qgroup-box"><h2 class="h">${esc(name)}<small>${items.length}</small></h2>${items.map(questLine).join('')}</section>`;
  return (almost.length ? block('Almost done', almost) : '') + names.map((n) => block(n, groups.get(n).sort(sort))).join('')
    || '<p class="note">No quests match.</p>';
}

async function renderQuests() {
  const key = routeKey();
  if (!maps.length) await loadMaps();
  const tasks = await api.get('/api/tasks');
  if (view !== 'quests') return;
  questList = tasks;
  const f = questFilter;
  const count = (s) => questList.filter((t) => t.status === s).length;
  // The open quest stays on screen while it reloads, so the panel keeps its place.
  const was = $('#qPanel');
  const old = was && sub && was.dataset.for === sub ? { id: sub, html: was.innerHTML } : null;
  const ok = show(key === routeKey() ? key : routeKey(), `<div class="quests">
    <div class="q-left">
      <div class="toolbar">
        <div class="seg" role="group" aria-label="Status">${[['active', 'Active'], ['available', 'Can start'], ['locked', 'Locked'], ['completed', 'Done'], ['failed', 'Failed'], ['all', 'All']]
          .map(([v, l]) => `<button type="button" data-status="${v}" aria-pressed="${f.status === v}">${l}<span class="count">${v === 'all' ? questList.length : count(v)}</span></button>`).join('')}</div>
        <div class="seg" role="group" aria-label="Group by">${[['map', 'By map'], ['trader', 'By trader']].map(([v, l]) => `<button type="button" data-group="${v}" aria-pressed="${f.group === v}">${l}</button>`).join('')}</div>
        <label class="chk"><input type="checkbox" id="qKappa" ${f.kappa ? 'checked' : ''}> Kappa only</label>
        <input class="search" type="search" id="qText" placeholder="Filter by quest or trader" aria-label="Filter by quest or trader" value="${esc(f.text)}">
      </div>
      <div class="q-list" id="qList" data-scroll="quests">${questListHtml()}${sweepNote()}</div>
    </div>
    <aside class="q-panel" id="qPanel" data-scroll="quest" data-for="${esc(old?.id ?? '')}">${old?.html ?? ''}</aside>
  </div>`);
  if (!ok) return;
  const redraw = () => { $('#qList').innerHTML = questListHtml() + sweepNote(); };
  const press = (attr, v) => { for (const b of $$(`button[data-${attr}]`, main)) b.setAttribute('aria-pressed', b.dataset[attr] === v); };
  for (const b of $$('button[data-status]', main)) b.addEventListener('click', () => { f.status = b.dataset.status; press('status', f.status); redraw(); });
  for (const b of $$('button[data-group]', main)) b.addEventListener('click', () => { f.group = b.dataset.group; localStorage.setItem('rd.questGroup', f.group); press('group', f.group); redraw(); });
  $('#qKappa').addEventListener('change', (e) => { f.kappa = e.target.checked; redraw(); });
  $('#qText').addEventListener('input', (e) => { f.text = e.target.value.trim(); clearTimeout(questTimer); questTimer = setTimeout(redraw, 120); });
  $('#qList').addEventListener('click', (e) => {
    const q = e.target.closest('[data-quest]');
    if (q) { openQuest(q.dataset.quest); return; }
    const sw = e.target.closest('[data-sweep]');
    if (sw) runSweep(sw.dataset.sweep === 'undo');
  });
  $('#qPanel').addEventListener('click', (e) => {
    const set = e.target.closest('button[data-set]');
    if (set) { api.post(`/api/tasks/${e.currentTarget.dataset.for}`, { status: set.dataset.set }); return; }
    const o = e.target.closest('[data-obj]');
    if (o) setObjective(o);
  });
  drawQuestPanel();
}

/** Picks a quest without redrawing the list. */
function openQuest(id) {
  sub = lastSub.quests = id;
  history.replaceState(null, '', `#quests/${id}`);
  for (const b of $$('[data-quest]', main)) { b.classList.toggle('on', b.dataset.quest === id); b.setAttribute('aria-pressed', b.dataset.quest === id); }
  $('#qPanel').scrollTop = 0;
  drawQuestPanel();
}

const WHY_SOURCE = {
  inferred: 'Worked out: a later quest you have needs this one done.',
  sweep: 'Worked out from your Tasks screenshots: unlocked for you but not on your Tasks tab. Press Reset if you haven’t done it.',
  screenshot: 'Seen on your Tasks tab.',
  log: 'From the game’s logs.',
  manual: 'Set by you.',
};

function questSteps(t) {
  if (t.status === 'completed') return '';
  return `<section class="qp-steps"><h2 class="h">Your progress<small>${questProgress(t)}%</small></h2>
    ${t.objectives.map((o) => `<div class="obj ${o.done >= o.count ? 'done' : ''}">
      ${o.count > 1
        ? `<span class="stepper"><button type="button" data-obj="${esc(o.id)}" data-v="${o.done - 1}" data-count="${o.count}" aria-label="One less">−</button><span>${o.done}/${o.count}</span><button type="button" data-obj="${esc(o.id)}" data-v="${o.done + 1}" data-count="${o.count}" aria-label="One more">+</button></span>`
        : `<input type="checkbox" data-obj="${esc(o.id)}" data-v="${o.done >= 1 ? 0 : 1}" data-count="1" ${o.done >= 1 ? 'checked' : ''} aria-label="${esc(o.text)}">`}
      <span class="text">${esc(o.text)}${o.optional ? ' <span class="faint">optional</span>' : ''}${o.foundInRaid ? ' <span class="tag fir">found in raid</span>' : ''}${o.items.length > 1 ? `<span class="sub"> ${esc(o.items.join(', '))}</span>` : ''}</span>
    </div>`).join('')}</section>`;
}

function questFixes(t) {
  const set = (status, label, title = '') => `<button class="btn small quiet" type="button" data-set="${status}" title="${esc(title)}">${label}</button>`;
  return `<section class="qp-fix">
    ${t.blockers.length ? `<p class="bad-text">Needs ${esc(t.blockers.join(', '))}</p>` : ''}
    ${t.notes.length ? `<p class="warn-text">${esc(t.notes.join('. '))}</p>` : ''}
    ${t.source ? `<p class="sub">${esc(WHY_SOURCE[t.source] ?? '')}</p>` : ''}
    <div class="qp-acts"><span class="sub">Wrong status? Set it to</span>
      ${t.status !== 'active' ? set('active', 'Started') : ''}
      ${t.status !== 'completed' ? set('completed', 'Done') : ''}
      ${!['failed', 'completed'].includes(t.status) ? set('failed', 'Failed') : ''}
      ${['active', 'completed', 'failed'].includes(t.status) && t.source !== 'inferred' ? set('none', 'Reset', 'Forget what was recorded for this quest') : ''}
      ${t.wikiLink ? `<a href="${esc(t.wikiLink)}" target="_blank" rel="noopener">Wiki page</a>` : ''}</div>
  </section>`;
}

async function drawQuestPanel() {
  const panel = $('#qPanel');
  const id = sub;
  const t = questList.find((x) => x.id === id);
  if (!t) {
    panel.dataset.for = '';
    panel.innerHTML = `<p class="empty">${id ? 'That quest isn’t in your list. It may be for the other faction.' : 'Pick a quest to see what to do, what to take and what it gives.'}</p>`;
    return;
  }
  const c = await getCard(id).catch(() => null);
  // Usually already loaded; otherwise the quest shows first and the wiki's part follows.
  const early = await Promise.race([getWiki(id), new Promise((done) => setTimeout(done, 30))]);
  if (sub !== id || !panel.isConnected) return;
  if (!c) { panel.innerHTML = '<p class="empty">Couldn’t load this quest.</p>'; return; }
  const at = panel.scrollTop;
  panel.dataset.for = id;
  panel.innerHTML = `<div class="taskcard docked">${cardHtml(c, early, questSteps(t))}</div>${questFixes(t)}`;
  panel.scrollTop = at;
  if (early !== undefined) return;
  const wiki = await getWiki(id);
  if (sub === id && panel.isConnected) $('.tc-dialogue', panel).textContent = wiki?.dialogue ?? '';
  if (sub === id && panel.isConnected) $('.tc-warn', panel).innerHTML = warnHtml(questWarnings(c, wiki));
}

async function runSweep(undo) {
  if (undo && !confirm('Undo every quest marked finished from your Tasks screenshots?')) return;
  const r = await api.post(undo ? '/api/tasks/sweep/undo' : '/api/tasks/sweep');
  if (!r.ok) alert((await r.json().catch(() => ({}))).error ?? 'That didn’t work.');
  await refreshState();
  render();
}

// Finished quests worked out from a full set of Tasks screenshots (the Tasks tab only lists running quests).
function sweepNote() {
  const sw = state.sweep ?? {};
  let body = '';
  if (sw.at) {
    body = `<p class="note">${plural(sw.count, 'quest')} marked done* from your Tasks screenshots ${ago(sw.at)}: they're unlocked for you but weren't on your Tasks tab. Wrong one? Open it and press Reset.</p>
      <div class="qp-acts"><button class="btn small quiet" type="button" data-sweep="again">Work it out again</button><button class="btn small quiet" type="button" data-sweep="undo">Undo all</button></div>`;
  } else if (sw.seen >= 10) {
    body = `<p class="note">Your Tasks screenshots show ${plural(sw.seen, 'running quest')}. Quests that are unlocked for you but not among them are most likely finished.</p>
      <div class="qp-acts"><button class="btn small" type="button" data-sweep="run">Mark those done</button></div>`;
  }
  return `<details class="catchup"><summary>Quests out of date?</summary>
    <p class="note">The game's logs keep quests up to date while RaidDesk runs. To catch up, press ${shotKey()} on each page of your Tasks tab in game.</p>${body}</details>`;
}

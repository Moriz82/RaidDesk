'use strict';

// ---------- Raid: which map next, which quests to do there, what to take, and a recap afterwards ----------

// ----- the plan: your quests for a map. Until you change it, it follows RaidDesk's suggestion. -----

const GOALS = [['quick', 'Most quests quickly'], ['kappa', 'Kappa'], ['story', 'Story ending']];
let goal = localStorage.getItem('rd.goal') ?? 'quick';
let suggested = null;    // last /api/raidplan answer
let raidMap = null;      // map name picked on the plan
let showOthers = false;

// "mode|map name" -> { ids: [quest ids] or null (follow the suggestion), extract: name or '' }
const plans = JSON.parse(localStorage.getItem('rd.plan') || '{}');
const savePlans = () => localStorage.setItem('rd.plan', JSON.stringify(plans));
const planEntry = (name) => (plans[`${state.mode}|${name}`] ??= { ids: null, extract: '' });

async function loadSuggested() {
  suggested = await api.get(`/api/raidplan?goal=${goal}`);
  return suggested;
}
const suggestionFor = (name) => suggested?.maps.find((m) => m.mapName === name) ?? null;

/** You're in a raid on this map right now, so its plan is the one it started with. */
const inRaidOn = (name) => !!raidSnap && !raidSnap.done && raidSnap.mapName === name && raidSnap.mode === state.mode
  && raidSnap.key === raidKeyNow() && RAIDING.includes(state.raid.phase);

/** The quests planned for a map. Ones with nothing left to do there drop out by themselves. */
function planFor(name) {
  const p = planEntry(name);
  const s = suggestionFor(name);
  const possible = s ? [...s.picks, ...s.others].map((q) => q.taskId) : [];
  const own = inRaidOn(name) ? raidSnap.ids : p.ids;
  const ids = own ? own.filter((id) => possible.includes(id)) : (s?.picks ?? []).map((q) => q.taskId);
  return { ids, extract: p.extract, manual: !!p.ids && !inRaidOn(name) };
}

function setInPlan(name, id, yes) {
  const ids = planFor(name).ids.filter((x) => x !== id);
  if (yes) ids.push(id);
  if (!inRaidOn(name)) { planEntry(name).ids = ids; savePlans(); return; }
  // During a raid the change is for this raid only, and the recap asks about it.
  raidSnap.ids = ids;
  saveSnap();
  const snap = raidSnap;
  if (yes) api.get('/api/tasks').then((tasks) => {
    for (const o of tasks.find((t) => t.id === id)?.objectives ?? []) snap.before[o.id] ??= o.done;
    if (raidSnap === snap) saveSnap();
  });
}

function resetPlan(name) {
  planEntry(name).ids = null;
  savePlans();
}

// ----- the raid you're in: its plan stays put while it runs, and the recap compares with how things were -----

let recapOpen = false;    // you chose to go through a raid this page didn't see
let raidSnap = JSON.parse(localStorage.getItem('rd.raid') || 'null'); // { key, mode, mapName, ids, before: {objective: done}, missed, done }
const saveSnap = () => localStorage.setItem('rd.raid', JSON.stringify(raidSnap));
const raidKeyNow = () => state.raid.loadingAt ?? state.raid.startedAt;

async function freezeRaid() {
  const { mapName } = state.raid;
  const key = raidKeyNow();
  if (!key || !mapName || raidSnap?.key === key) return;
  const mode = state.mode;
  const [tasks] = await Promise.all([api.get('/api/tasks'), loadSuggested()]);
  if (raidSnap?.key === key || state.mode !== mode) return;
  const plan = planFor(mapName);

  const before = {};
  for (const t of tasks) if (plan.ids.includes(t.id)) for (const o of t.objectives) before[o.id] = o.done;
  raidSnap = { key, mode, mapName, ids: plan.ids, before, done: false };
  raidMap = mapName; // the plan page shows this raid's plan until its recap is finished
  saveSnap();
}

/** The raid to ask about: it ended in the last 12 hours and you haven't finished its recap. */
function recapDue() {
  const r = state.raid;
  if (r.phase !== 'Ended' || !r.startedAt || !r.endedAt || !r.mapName) return null;
  if (Date.now() - new Date(r.endedAt) > 12 * 3600 * 1000) return null;
  const snap = raidSnap?.key === raidKeyNow() ? raidSnap : null;
  if (snap?.done) return null;
  if (snap && snap.mode !== state.mode) return null;
  return snap ?? { key: raidKeyNow(), mode: state.mode, mapName: r.mapName, ids: planFor(r.mapName).ids, before: null, missed: true, done: false };
}

const raidSnapIs = (snap) => raidSnap?.key === snap.key;

function finishRecap(snap) {
  recapOpen = false;
  raidSnap = { ...snap, done: true };
  saveSnap();
  raidMap = null;
  render();
}

// Done at a trader or workbench: not something a raid finishes.
const AT_TRADER = ['giveItem', 'giveQuestItem', 'buildWeapon'];

/** A quest's open work on a map: what's tied to it, plus what can be done anywhere. */
function workOn(task, mapIds) {
  return task.objectives.filter((o) => !AT_TRADER.includes(o.type) && (!o.mapIds.length || o.mapIds.some((m) => mapIds.includes(m))));
}

function recapHtml(snap, tasks) {
  if (snap.missed && !recapOpen && !raidSnapIs(snap)) {
    return `<section class="recap short"><p>You were on <b>${esc(snap.mapName)}</b> ${ago(state.raid.endedAt)}. Get anything done?</p>
      <button class="btn small" type="button" id="recapOpen">Go through it</button><button class="btn small quiet" type="button" id="recapDone">Skip</button></section>`;
  }
  const mapIds = suggestionFor(snap.mapName)?.mapIds ?? [state.raid.mapId];
  const mins = Math.round((new Date(state.raid.endedAt) - new Date(state.raid.startedAt)) / 60000);
  const quests = snap.ids.map((id) => tasks.find((t) => t.id === id)).filter(Boolean);
  const row = (t, o) => {
    const done = o.done >= o.count;
    const was = snap.before[o.id];
    const recorded = was != null && o.done > was;
    const ctl = o.count > 1
      ? `<span class="stepper"><button type="button" data-obj="${esc(o.id)}" data-v="${o.done - 1}" data-count="${o.count}" aria-label="One less">−</button><span>${o.done}/${o.count}</span><button type="button" data-obj="${esc(o.id)}" data-v="${o.done + 1}" data-count="${o.count}" aria-label="One more">+</button></span>`
      : `<input type="checkbox" data-obj="${esc(o.id)}" data-v="${done ? 0 : 1}" data-count="1" ${done ? 'checked' : ''} aria-label="${esc(o.text)}">`;
    return `<li class="${done ? 'done' : ''}"><label>${ctl}<span>${esc(o.text)}</span></label>${recorded ? '<span class="tag ready">marked this raid</span>' : ''}</li>`;
  };
  const list = quests.map((t) => {
    const work = workOn(t, mapIds).filter((o) => (snap.before[o.id] ?? 0) < o.count);
    const over = t.status === 'completed' || t.status === 'failed';
    return `<section class="recap-q ${t.status}">
      <header><b data-card="${esc(t.id)}">${esc(t.name)}</b><span class="sub">${esc(t.trader)}</span>
        ${t.status === 'completed' ? '<span class="tag ready">done</span>' : t.status === 'failed' ? '<span class="tag bad">failed</span>' : ''}
        ${t.status === 'active' ? `<button class="btn small quiet" type="button" data-task="${esc(t.id)}" data-set="failed">It failed</button>` : ''}
        ${t.status === 'failed' ? `<button class="btn small quiet" type="button" data-task="${esc(t.id)}" data-set="active">Undo</button>` : ''}</header>
      ${over ? '' : `<ul>${work.map((o) => row(t, o)).join('') || '<li class="sub">Nothing left to do on this map.</li>'}</ul>`}
    </section>`;
  }).join('');
  return `<section class="recap">
    <header class="recap-head"><div><h2>How did ${esc(snap.mapName)} go?</h2>
      <p class="sub">${mins} min, ended ${ago(state.raid.endedAt)}. Tick what you got done. Nothing is marked unless you click it.${!snap.missed ? '' : ' This page was closed during the raid, so it shows your current plan.'}</p></div>
      <button class="btn primary" type="button" id="recapDone">Finish recap</button></header>
    <div class="recap-list">${list || '<p class="note">No quests were planned for this raid.</p>'}</div>
  </section>`;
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
      render();
    });
  }
  for (const i of $$('[data-arena-kills]', main)) {
    i.addEventListener('change', async () => {
      const v = parseInt(i.value, 10);
      await api.post(`/api/arena/matches/${encodeURIComponent(i.dataset.arenaKills)}`, { kills: Number.isFinite(v) ? v : -1 });
    });
  }
}

// ----- the page -----

function winBlock(w) {
  return `<div class="win">
    <div class="top">${w.kind === 'handin' ? `<a class="title" href="#quests/${esc(w.id)}" data-card="${esc(w.id)}">${esc(w.title)}</a>` : `<span class="title">${esc(w.title)}</span>`}${w.ready ? '<span class="tag ready">ready</span>' : ''}</div>
    <div class="tiles">${w.items.map((i) => tile(i.iconLink, i.bg, `${i.have}/${i.need}`, `${i.name}: you have ${i.have}, it takes ${i.need}${i.uses ? ` (${i.uses})` : ''}`, haveClass(i.have, i.need))).join('')}</div>
    <div class="note">${esc(w.detail)}</div>
  </div>`;
}

function pickHtml(q, task, mapIds, n) {
  const work = task ? workOn(task, mapIds).filter((o) => !o.optional && o.done < o.count) : [];
  return `<li class="pick">
    <span class="pick-n">${n}</span>
    <div class="pick-body">
      <div class="pick-top"><a class="pick-name" href="#quests/${esc(q.taskId)}" data-card="${esc(q.taskId)}">${esc(q.name)}</a>
        <span class="sub">${esc(q.trader)}</span></div>
      <ul class="pick-work">${work.map((o) => `<li>${esc(o.text)}${o.count > 1 ? ` <b>${o.done}/${o.count}</b>` : ''}${o.foundInRaid ? ' <span class="tag fir">found in raid</span>' : ''}</li>`).join('')}</ul>
      <p class="pick-why">${q.why.map((w) => `<span>${esc(w)}</span>`).join('')}${q.missingKeys.length ? `<span class="bad-text">no ${esc(q.missingKeys.join(', '))} in your stash</span>` : ''}</p>
    </div>
    <button class="btn small quiet" type="button" data-drop="${esc(q.taskId)}" aria-label="Leave ${esc(q.name)} out of this raid">Remove</button>
  </li>`;
}

async function renderRaid() {
  const key = routeKey();
  const [plan, feed, arena] = await Promise.all([api.get('/api/plan'), api.get('/api/feed'), api.get('/api/arena').catch(() => null), loadSuggested()]);
  const recap = recapDue();
  const [tasks, story] = await Promise.all([recap ? api.get('/api/tasks') : null, goal === 'story' ? api.get('/api/story').catch(() => null) : null]);
  // The page was closed during that raid: count from how things are now, so what you tick stays listed.
  if (recap && !recap.before) recap.before = Object.fromEntries(tasks.flatMap((t) => t.objectives.map((o) => [o.id, o.done])));
  const list = suggested.maps.filter((x) => x.raidable || inRaidOn(x.mapName));
  const m = list.find((x) => x.mapName === raidMap) ?? list[0];
  const byId = new Map([...plan.active, ...plan.available].map((t) => [t.id, t]));

  let body;
  let mine = null;
  if (!m) {
    body = '<h1 class="raid-map">No raid work yet</h1><p class="note">Accept quests in game and they show up here.</p><p><a href="#raid/map">Open the map</a></p>';
  } else {
    mine = planFor(m.mapName);
    const all = [...m.picks, ...m.others];
    const picks = mine.ids.map((id) => all.find((q) => q.taskId === id)).filter(Boolean);
    const rest = all.filter((q) => !mine.ids.includes(q.taskId));
    const finish = picks.filter((q) => q.finishes).length;
    body = `
      <div class="raid-head">
        <div><p class="kicker">${m === list[0] ? 'Best next raid' : 'Raid plan'}</p>
          <h1 class="raid-map">${esc(m.mapName)}</h1>
          <p class="raid-sum">${plural(picks.length, 'quest')}${finish ? `, <b>${finish}</b> you can finish here` : ''}${mine.manual ? ' <button class="btn small quiet" type="button" id="planReset">Back to the suggestion</button>' : ''}</p></div>
        <button class="btn primary big" type="button" id="openMap">Open map</button>
      </div>
      <section id="packing" class="packing" ${packed.map === m.mapName && packed.html ? '' : 'hidden'}>${packed.map === m.mapName ? packed.html : ''}</section>
      ${storyNote(story, m)}
      <ol class="picks">${picks.map((q, i) => pickHtml(q, byId.get(q.taskId), m.mapIds, i + 1)).join('') || '<li class="note">No quests in this raid. Add some below.</li>'}</ol>
      ${rest.length ? `<details class="others" id="others" ${showOthers ? 'open' : ''}><summary>Add another quest <span class="count">${rest.length}</span></summary>
        <ul>${rest.map((q) => `<li><button class="btn small" type="button" data-add="${esc(q.taskId)}" aria-label="Add ${esc(q.name)} to this raid">Add</button>
          <span class="names" data-card="${esc(q.taskId)}">${esc(q.name)}</span>${pctTag(q)} <span class="sub">${esc([q.trader, ...q.why].join(' · '))}</span></li>`).join('')}</ul></details>` : ''}`;
  }

  const since = Date.now() - 48 * 3600 * 1000;
  const rewards = feed.filter((f) => f.kind === 'reward' && new Date(f.at).getTime() > since).slice(0, 4);
  const ready = (plan.stash?.handIn ?? []).filter((w) => w.ready);
  const buildable = (plan.stash?.build ?? []).filter((w) => w.ready);
  const block = (title, note, html) => (html ? `<section><h2 class="h">${title}${note ? `<small>${note}</small>` : ''}</h2>${html}</section>` : '');
  const side = [
    plan.warnings.length ? `<div class="setup">${plan.warnings.map((w) => `<p>${esc(w)}</p>`).join('')}<a href="#progress/settings">Open settings</a></div>` : '',
    block('Collect', 'rewards from the last 48 hours', rewards.map((r) => `<div class="reward">${esc(r.text)} <span class="faint">${ago(r.at)}</span></div>`).join('')),
    plan.stash
      ? block('Hand in now', `stash scanned ${ago(plan.stash.scannedAt)}`, ready.length
        ? ready.slice(0, 4).map(winBlock).join('') + (ready.length > 4 ? `<a href="#stash/handin">All ${ready.length}</a>` : '')
        : '<p class="note">Your stash doesn’t fully cover a hand-in yet. <a href="#stash/handin">See what’s close</a></p>')
      : block('Scan your stash', '', `<p class="note">Then RaidDesk knows what you can hand in and which keys you have. In game, open your stash and press ${shotKey()}, scroll, and press it again.</p>`),
    block('Build now', '', buildable.slice(0, 3).map(winBlock).join('')),
    block('Start at traders', '', plan.available.length ? `<ul class="next-list">${plan.available.slice(0, 5).map((t) => `<li><a href="#quests/${esc(t.id)}" data-card="${esc(t.id)}">${esc(t.name)}</a> <span class="sub">${esc(t.trader)}</span></li>`).join('')}</ul>` : ''),
  ].join('');

  const ok = show(key, `<div class="raid">
    <div class="raid-main">
      ${recap ? recapHtml(recap, tasks) : ''}
      ${arena?.open ? arenaBlock(arena, true) : ''}
      <div class="raid-tools">
        <div class="seg" role="group" aria-label="Plan for">${GOALS.map(([k, l]) => `<button type="button" data-goal="${k}" aria-pressed="${goal === k}">${l}</button>`).join('')}</div>
        <div class="alt-maps" role="group" aria-label="Map">${list.map((x) => `<button type="button" data-map="${esc(x.mapName)}" aria-pressed="${x === m}">${esc(x.mapName)}</button>`).join('')}</div>
      </div>
      ${body}
    </div>
    <aside class="side">${side}</aside>
  </div>`);
  if (!ok) return;

  if (arena?.open) wireArena();
  if (recap) wireRecap(recap);
  for (const b of $$('[data-goal]', main)) b.addEventListener('click', () => { goal = b.dataset.goal; localStorage.setItem('rd.goal', goal); raidMap = null; render(); });
  for (const b of $$('[data-map]', main)) b.addEventListener('click', () => { raidMap = b.dataset.map; render(); });
  if (!m) return;
  const edit = (id, yes) => { raidMap = m.mapName; setInPlan(m.mapName, id, yes); render(); };
  for (const b of $$('[data-drop]', main)) b.addEventListener('click', () => edit(b.dataset.drop, false));
  for (const b of $$('[data-add]', main)) b.addEventListener('click', () => edit(b.dataset.add, true));
  $('#others')?.addEventListener('toggle', (e) => { showOthers = e.target.open; });
  $('#planReset')?.addEventListener('click', () => { resetPlan(m.mapName); render(); });
  $('#openMap').addEventListener('click', () => { mapId = m.mapIds[0]; go('raid/map'); });
  drawPacking(m, mine.ids);
}

/** With the story goal: tarkov.dev doesn't list story chapters as quests, so say which ones use this map. */
function storyNote(s, m) {
  if (!s?.available) return '';
  const ending = s.progress.ending;
  if (!ending) return '<p class="note">Pick your ending under <a href="#progress/story">Progress, Story</a> to plan for it.</p>';
  const open = (s.story.chapters ?? []).filter((c) => !c.optional && !c.optionalFor?.includes(ending)
    && (!c.endings?.length || c.endings.includes(ending)) && s.progress.chapters?.[c.id] !== 'completed' && c.maps?.includes(m.mapName));
  return open.length ? `<p class="story-note">Story chapters that use this map: ${open.map((c) => `<b>${esc(c.name)}</b>`).join(', ')}. <a href="#progress/story">See the steps</a></p>` : '';
}

/** Saves what an objective's box or +/- button stands for. The buttons move on at once, so quick clicks all count. */
function setObjective(b) {
  const value = Math.max(0, Math.min(Number(b.dataset.count), Number(b.dataset.v)));
  const step = b.closest('.stepper');
  if (step) {
    const [less, more] = $$('[data-obj]', step);
    less.dataset.v = value - 1;
    more.dataset.v = value + 1;
    $('span', step).textContent = `${value}/${b.dataset.count}`;
  }
  return api.post(`/api/objectives/${b.dataset.obj}`, { value });
}

function wireRecap(snap) {
  const box = $('.recap', main);
  const keep = () => { if (raidSnap?.key !== snap.key) { raidSnap = snap; saveSnap(); } };
  for (const b of $$('[data-obj]', box)) {
    b.addEventListener(b.tagName === 'INPUT' ? 'change' : 'click', () => {
      keep();
      setObjective(b);
    });
  }
  for (const b of $$('[data-set]', box)) b.addEventListener('click', () => { keep(); api.post(`/api/tasks/${b.dataset.task}`, { status: b.dataset.set }); });
  $('#recapOpen')?.addEventListener('click', () => { recapOpen = true; render(); });
  $('#recapDone').addEventListener('click', () => finishRecap(snap));
}

let packingKey = null;
const packed = { map: '', html: '' }; // the last list, shown while the next one loads so the page doesn't jump
async function drawPacking(m, ids) {
  const key = (packingKey = `${m.mapName}|${ids.join(',')}`);
  if (!ids.length) { packed.html = ''; $('#packing').hidden = true; return; }
  const s = await api.get(`/api/setup?map=${encodeURIComponent(m.mapIds[0])}&tasks=${ids.map(encodeURIComponent).join(',')}`).catch(() => null);
  const box = $('#packing');
  if (!box || packingKey !== key) return;
  const html = loadoutHtml(s);
  Object.assign(packed, { map: m.mapName, html });
  box.hidden = !html;
  box.innerHTML = html;
}

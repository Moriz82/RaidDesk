'use strict';

// ---------- Progress: Kappa, traders, raids and Arena at a glance, and settings. Story and quest choices are in story.js. ----------

const progressShell = () => `<header class="page-head">${subnav([['overview', 'Overview'], ['story', 'Story'], ['choices', 'Quest choices'], ['settings', 'Settings']])}</header>`;

const meter = (done, total, label) => `<div class="meter" role="img" aria-label="${esc(`${label}: ${done} of ${total}`)}"><i style="width:${total ? (done / total) * 100 : 0}%"></i></div>`;

async function renderOverview() {
  const key = routeKey();
  const [tasks, traders, raids, feed, arena, forKappa] = await Promise.all([
    api.get('/api/tasks'), api.get('/api/traders'), api.get('/api/raids'), api.get('/api/feed'), api.get('/api/arena').catch(() => null),
    api.get('/api/raidplan?goal=kappa')]);
  const done = (list) => list.filter((t) => t.status === 'completed').length;
  const kappa = tasks.filter((t) => t.kappa);
  const light = tasks.filter((t) => t.lightkeeper);
  // What to work on for Kappa: Kappa quests themselves, and quests the Kappa raid plan says lead to one.
  const leads = new Set(forKappa.maps.flatMap((m) => [...m.picks, ...m.others]).filter((q) => q.why.some((w) => w.includes('Kappa'))).map((q) => q.taskId));
  const next = tasks.filter((t) => ['active', 'available'].includes(t.status) && (t.kappa || leads.has(t.id)))
    .sort((a, b) => questProgress(b) - questProgress(a) || b.unlocks - a.unlocks);
  const byTrader = [...new Set(tasks.map((t) => t.trader))].map((name) => {
    const list = tasks.filter((t) => t.trader === name);
    return { name, done: done(list), total: list.length, info: traders.find((x) => x.name === name) };
  }).sort((a, b) => b.total - a.total);
  // Traders without quests in your list still have a loyalty level.
  for (const t of traders) if (!byTrader.some((r) => r.name === t.name)) byTrader.push({ name: t.name, done: 0, total: 0, info: t });
  const guessed = tasks.filter((t) => t.status === 'completed' && ['inferred', 'sweep'].includes(t.source)).length;
  const goalBox = (label, list, note = '') => `<div class="goal"><div class="goal-top"><span>${label}</span><b>${done(list)}<small> of ${list.length}</small></b></div>
    ${meter(done(list), list.length, label)}${note ? `<p class="note">${note}</p>` : ''}</div>`;
  const loyalty = (t) => (!t ? '<span></span>' : `<select data-trader="${esc(t.id)}" aria-label="${esc(t.name)} loyalty level" title="${t.floor > 1 && !t.level ? `At least LL${t.floor} from your quests` : ''}">
    <option value="0" ${!t.level ? 'selected' : ''}>${t.floor > 1 ? `LL${t.floor}+` : 'Not set'}</option>
    ${t.levels.map((l) => `<option value="${l.level}" ${t.level === l.level ? 'selected' : ''}>LL${l.level}</option>`).join('')}</select>`);

  const ok = show(key, `<div class="page">${progressShell()}
    <div class="goals">
      ${goalBox('Kappa quests', kappa)}
      ${light.length ? goalBox('Lightkeeper quests', light) : ''}
      ${goalBox('All quests', tasks, guessed ? `${guessed} worked out rather than seen in the logs` : '')}
    </div>
    <div class="over-cols">
      <section><h2 class="h">Next for Kappa<small>${next.length} you can work on</small></h2>
        ${next.slice(0, 14).map((t) => `<a class="qline ${t.status}" href="#quests/${esc(t.id)}" data-card="${esc(t.id)}"><span class="ql-name">${esc(t.name)}</span>
          <span class="ql-meta">${esc(t.trader)}${t.kappa ? '' : ' · leads to Kappa'}</span>
          ${t.status === 'active' ? `<span class="bar-mini"><i style="width:${questProgress(t)}%"></i></span><span class="ql-pct">${questProgress(t)}%</span>` : '<span class="state available">Can start</span>'}</a>`).join('')
          || '<p class="note">Nothing you can work on now leads to Kappa.</p>'}
      </section>
      <section><h2 class="h">Traders<small>quests done, loyalty level</small></h2>
        ${byTrader.map((r) => `<div class="trader"><span>${esc(r.name)}</span>${r.total ? `${meter(r.done, r.total, r.name)}<span class="sub">${r.done}/${r.total}</span>` : '<span></span><span></span>'}${loyalty(r.info)}</div>`).join('')}
      </section>
      <div>
        <section><h2 class="h">Raids</h2>
          <div class="feed">${raids.slice(0, 12).map((r) => `<div class="line"><span class="grow">${esc(r.mapName ?? '?')}</span><span class="sub">${r.startedAt && r.endedAt ? clock(new Date(r.endedAt) - new Date(r.startedAt)) : ''}</span><span class="when">${ago(r.endedAt)}</span></div>`).join('') || '<p class="note">No raids recorded yet.</p>'}</div></section>
        <section><h2 class="h">Activity</h2>
          <div class="feed">${feed.slice(0, 12).map((f) => `<div class="line"><span class="grow">${esc(f.text)}</span><span class="when">${ago(f.at)}</span></div>`).join('') || '<p class="note">Nothing yet.</p>'}</div></section>
        ${arena?.total ? arenaBlock(arena, false) : ''}
      </div>
    </div></div>`);
  if (!ok) return;
  for (const sel of $$('select[data-trader]', main)) sel.addEventListener('change', () => api.post(`/api/traders/${sel.dataset.trader}`, { value: parseInt(sel.value, 10) }));
  wireArena();
}

async function renderSettings() {
  const s = state;
  const floorNote = s.level && s.levelFloor > s.level
    ? `RaidDesk uses the level you typed. ${esc(s.levelBecause ?? 'A quest you have')} is listed at level ${s.levelFloor}, but quest data is sometimes wrong.`
    : s.levelFloor > 1
      ? `The game doesn't log your level. ${esc(s.levelBecause ?? 'A quest you have')} needs level ${s.levelFloor}, so you're at least that.`
      : "The game doesn't log your level, so type it in.";
  const check = (ok, text) => `<li class="${ok ? '' : 'no'}">${text}</li>`;
  const ok = show(routeKey(), `<div class="page">${progressShell()}<div class="settings">
    <div>
      <section><h2 class="h">You</h2>
        <div class="big-inputs">
          <label>Level<input id="pLevel" type="number" min="1" max="100" value="${s.level ?? ''}" placeholder="${s.levelFloor > 1 ? '≥' + s.levelFloor : '?'}"></label>
          <label>Faction<select id="pFaction"><option value="">Not set</option><option ${s.faction === 'USEC' ? 'selected' : ''}>USEC</option><option ${s.faction === 'BEAR' ? 'selected' : ''}>BEAR</option></select></label>
        </div>
        <p class="note">${floorNote}</p>
        <p class="note">Trader levels are on the <a href="#progress/overview">Overview</a>, Hideout levels under <a href="#stash/build">Stash, Build</a>.</p>
      </section>
      <section><h2 class="h">Options</h2>
        <p><label><input type="checkbox" id="autoSwitch" ${s.settings.autoSwitchViews ? 'checked' : ''}> Open the map when a raid loads, and the recap when it ends</label></p>
        <p><label><input type="checkbox" id="itemCheck" ${s.settings.itemCheck !== false ? 'checked' : ''}> Item check: hold <kbd>Shift</kbd> and click an item in Tarkov to see its value and what needs it</label><br>
          <span class="note">Reads the screen around the mouse. Tarkov must run borderless or windowed.</span></p>
        <p><label>Turn your map marker by <input id="heading" type="number" step="90" value="${s.settings.headingOffset ?? 0}"> degrees</label> <span class="note">if it points the wrong way</span></p>
      </section>
    </div>
    <section><h2 class="h">Where the data comes from</h2>
      <ul class="checks">
        ${check(!!s.logsFolder, s.logsFolder ? `Reading the game's logs in ${esc(s.logsFolder)}` : 'Game logs not found yet; they appear when you launch Tarkov')}
        ${check(!!s.screenshotsFolder, s.screenshotsFolder ? `Watching screenshots in ${esc(s.screenshotsFolder)}` : 'No screenshots folder yet; it appears with your first screenshot')}
        ${check(['fresh', 'cached'].includes(s.data.status), `Game data from tarkov.dev, ${ago(s.data.fetchedAt)}`)}
      </ul>
      <ul class="plain">
        <li>Quests you accept, hand in or fail, raids and the game mode come from the game's own log files.</li>
        <li>Screenshots you take in a raid put you on the map. Ones in menus are read as stash or Tasks scans with Windows' text recognition.</li>
        <li>Nothing touches the game: no memory reading, no input, no overlay. Only public game data and pictures are downloaded.</li>
        <li>Your data is saved in ${esc(s.dataFolder)}.</li>
      </ul>
    </section>
  </div></div>`);
  if (!ok) return;
  $('#pLevel').addEventListener('change', async (e) => {
    const v = parseInt(e.target.value, 10);
    await api.post('/api/profile', { level: v >= 1 && v <= 100 ? v : null });
  });
  $('#pFaction').addEventListener('change', (e) => api.post('/api/profile', { faction: e.target.value || 'none' }));
  $('#autoSwitch').addEventListener('change', (e) => api.post('/api/settings', { autoSwitchViews: e.target.checked }));
  $('#itemCheck').addEventListener('change', (e) => api.post('/api/settings', { itemCheck: e.target.checked }));
  $('#heading').addEventListener('change', (e) => api.post('/api/settings', { headingOffset: parseFloat(e.target.value) || 0 }));
}

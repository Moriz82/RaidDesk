'use strict';

// ---------- Stash: what to keep, hand in, build and sell. Keep is in items.js, Build in hideout.js. ----------

let stashAdd = '';       // text in "Add or lock an item by hand"
let stashText = '';      // filter on All items
let addTimer = null;

/** The top of every Stash tab: the tabs and how fresh the scan is. */
function stashShell() {
  const scan = state.stash;
  const status = scan.status === 'reading' ? `<span class="warn-text">Reading ${esc(scan.file)}…</span>`
    : scan.scannedAt ? `Scanned ${ago(scan.scannedAt)}, ${plural(scan.kinds, 'kind')} of item` : 'Not scanned yet';
  return `<header class="page-head">
    ${subnav([['keep', 'Keep'], ['handin', 'Hand in'], ['build', 'Build'], ['sell', 'Sell'], ['all', 'All items']])}
    <div class="scan-state">${status}${scan.status === 'error' && scan.error ? ` <span class="bad-text">${esc(scan.error)}</span>` : ''}
      ${sub === 'all' ? '' : ' <a href="#stash/all">Scan and corrections</a>'}</div>
  </header>`;
}

const noScan = () => `<div class="cta"><p>Scan your stash first.</p>
  <p class="note">In game, open your stash and press ${shotKey()}. Scroll about half a screen and press it again.</p></div>`;

async function renderHandIn() {
  const key = routeKey();
  const sp = (await api.get('/api/plan')).stash;
  const ready = sp?.handIn.filter((w) => w.ready) ?? [];
  const close = sp?.handIn.filter((w) => !w.ready) ?? [];
  const grid = (list) => `<div class="win-grid">${list.map(winBlock).join('')}</div>`;
  show(key, `<div class="page">${stashShell()}${sp ? `
    <section><h2 class="h">Ready<small>your stash covers these</small></h2>${ready.length ? grid(ready) : '<p class="note">Nothing is fully covered yet.</p>'}</section>
    <section><h2 class="h">Partly covered<small>${close.length}</small></h2>${close.length ? grid(close) : '<p class="note">Nothing else in your stash matches a hand-in.</p>'}</section>
    <p class="note">The scan can't see whether an item was found in raid, so check that in game before you hand it in.</p>` : noScan()}</div>`);
}

const lockButton = (r) => `<button class="lock ${r.keep ? 'on' : ''}" type="button" data-lock="${esc(r.itemId)}" data-keep="${r.keep ? 0 : r.count}"
  title="${r.keep ? 'Unlock' : 'Lock: keep these, never suggest selling them'}" aria-pressed="${!!r.keep}" aria-label="${r.keep ? 'Unlock' : 'Lock'} ${esc(r.name)}">${LOCK_ICON}</button>`;

async function renderSell() {
  const key = routeKey();
  const sp = (await api.get('/api/plan')).stash;
  const rows = (sp?.rows ?? []).filter((r) => r.bucket === 'sell' && r.sellPrice > 0 && r.spare > 0)
    .sort((a, b) => b.sellPrice * b.spare - a.sellPrice * a.spare);
  const ok = show(key, `<div class="page">${stashShell()}${sp ? `
    <p class="sell-total"><b>${rub(rows.reduce((n, r) => n + r.sellPrice * r.spare, 0))}</b> of items nothing needs</p>
    ${rows.length ? `<table class="inv"><thead><tr><th></th><th>Item</th><th class="num">Spare</th><th>Sell to</th><th class="num">Each</th><th class="num">Total</th><th></th></tr></thead><tbody>
      ${rows.map((r) => `<tr><td class="c-icon">${tile(r.iconLink, r.bg, '', r.name, 'short')}</td>
        <td><button type="button" class="linkish" data-openitem="${esc(r.itemId)}">${esc(r.name)}</button>${r.keep ? `<div class="sub">keeping ${r.keep}</div>` : ''}</td>
        <td class="num">${r.spare}</td><td>${esc(r.sellTo)}</td><td class="num">${rub(r.sellPrice)}</td><td class="num"><b>${rub(r.sellPrice * r.spare)}</b></td>
        <td class="c-lock">${lockButton(r)}</td></tr>`).join('')}
    </tbody></table>` : '<p class="note">Everything you have is needed or locked.</p>'}
    <p class="note">Prices are tarkov.dev's 24-hour flea average or the best trader offer. The scan can't see which items were found in raid, so some may only sell to traders.</p>` : noScan()}</div>`);
  if (ok) wireStashCommon();
}

async function renderAllItems() {
  const key = routeKey();
  const [plan, meta, locks] = await Promise.all([api.get('/api/plan'), api.get('/api/stash'), api.get('/api/keep')]);
  const sp = plan.stash;
  const WHAT = { now: 'Needed now', later: 'Needed later', keep: 'Locked', sell: 'Not needed' };
  const rows = [...(sp?.rows ?? [])].sort((a, b) => a.name.localeCompare(b.name));
  const ok = show(key, `<div class="page">${stashShell()}
    <div class="all-cols">
      <section><h2 class="h">Everything scanned<small>fix a count if the scan got it wrong</small></h2>
        ${sp ? `<input class="search" id="allText" type="search" placeholder="Filter these items" aria-label="Filter these items" value="${esc(stashText)}">
        <table class="inv" id="allRows"><tbody>${rows.map((r) => `<tr data-name="${esc(`${r.name} ${r.shortName}`.toLowerCase())}">
          <td class="c-icon">${tile(r.iconLink, r.bg, '', r.name, 'short')}</td>
          <td><button type="button" class="linkish" data-openitem="${esc(r.itemId)}">${esc(r.name)}</button><div class="sub">${esc(r.for.slice(0, 3).join(', '))}${r.for.length > 3 ? ` +${r.for.length - 3} more` : ''}</div></td>
          <td class="sub">${WHAT[r.bucket] ?? ''}</td>
          <td><span class="stepper"><button type="button" data-item="${esc(r.itemId)}" data-v="${r.count - 1}" aria-label="One less">−</button><span>${r.count}</span><button type="button" data-item="${esc(r.itemId)}" data-v="${r.count + 1}" aria-label="One more">+</button></span></td>
          <td class="c-lock">${lockButton(r)}</td></tr>`).join('')}</tbody></table>` : noScan()}
      </section>
      <div>
        <section><h2 class="h">Scanning</h2>
          <ol class="howto-scan">
            <li>Open your stash in a menu and press ${shotKey()} (Tarkov's screenshot key).</li>
            <li>Scroll and press it again. Overlap is fine: items seen twice are counted once.</li>
            <li>For cases, backpacks and rigs, open their windows side by side, then press ${shotKey()}.</li>
            <li>After a raid, screenshot only the part that changed. The rest stays as it was.</li>
          </ol>
          ${sp ? '<div class="qp-acts"><button class="btn small" type="button" id="rescan" title="Read the same screenshots again with the latest recognition">Read these screenshots again</button><button class="btn small quiet" type="button" id="clearScan">Clear scan</button></div>' : ''}
          ${meta.unreadSample.length ? `<details class="conds"><summary>Words that didn't match an item</summary><p class="note">${esc(meta.unreadSample.slice(0, 40).join(', '))}</p></details>` : ''}
        </section>
        ${addBlock()}
        ${lockBlock(locks)}
      </div>
    </div></div>`);
  if (!ok) return;
  for (const b of $$('button[data-item]', main)) b.addEventListener('click', () => api.post(`/api/stash/items/${b.dataset.item}`, { value: Math.max(0, parseInt(b.dataset.v, 10)) }));
  const filter = () => { for (const r of $$('#allRows tr')) r.hidden = !r.dataset.name.includes(stashText.toLowerCase()); };
  $('#allText')?.addEventListener('input', (e) => { stashText = e.target.value.trim(); filter(); });
  filter();
  wireStashCommon();
}

const LOCK_ICON = '<svg viewBox="0 0 16 16" width="15" height="15" aria-hidden="true"><path d="M4.5 7V5a3.5 3.5 0 0 1 7 0v2" fill="none" stroke="currentColor" stroke-width="1.6"/><rect x="3" y="7" width="10" height="7.5" rx="1.2" fill="currentColor"/></svg>';

function wireStashCommon() {
  for (const b of $$('[data-openitem]', main)) b.addEventListener('click', () => openItem(b.dataset.openitem));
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
  return `<section><h2 class="h">Add or lock an item by hand</h2>
    <div class="inv-tools"><input class="search" id="addSearch" type="search" placeholder="Type an item name, e.g. Salewa" value="${esc(stashAdd)}" autocomplete="off"></div>
    <div class="add-results" id="addResults"></div></section>`;
}

function wireAdd() {
  const box = $('#addSearch');
  if (!box) return;
  const run = async () => {
    const q = box.value.trim();
    stashAdd = q;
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
  if (stashAdd) run();
}

async function clearScan() {
  if (confirm('Clear the stash scan? Your quests and settings stay as they are.')) await api.post('/api/stash/clear');
}

'use strict';

// Items: everything your quests, Hideout, story, wishlist and locks need, laid out like a stash grid, with an
// inspect panel. Also the item check: Shift + click an item in Tarkov and its verdict pops up here.

const itemFilter = { kind: 'all', now: false, anyOf: false, text: '' };
let itemsData = null;      // last /api/items/needed
let itemChecks = [];       // last /api/itemchecks
let itemPinned = null;     // id shown in the inspect panel
let itemLookup = null;     // a report fetched for an item nothing needs (from the search)

const VERDICT = { keep: 'Keep', later: 'Keep for later', sell: 'Sell', spare: 'Spare', none: 'Not needed' };
const NEED_KIND = { quest: 'Quest', hideout: 'Hideout', story: 'Story', wishlist: 'Wishlist', keep: 'Locked' };

const counted = (n) => n.kind !== 'keep' && n.kind !== 'wishlist';
const needTotal = (r) => r.needNow + r.needLater;
// Hand-ins that take "any N of these many" (any 15 helmets) don't make one item needed on their own.
const onlyPools = (r) => r.needs.length > 0 && r.needs.every((n) => n.anyOf > 3);
const neededNow = (r) => r.needs.some((n) => n.now && n.kind !== 'keep');
const wishOf = (r) => r.needs.find((n) => n.kind === 'wishlist')?.count ?? 0;
const keepOf = (r) => r.needs.find((n) => n.kind === 'keep')?.count ?? 0;

function itemMatches(r) {
  const f = itemFilter;
  if (!f.anyOf && onlyPools(r) && !wishOf(r) && !keepOf(r)) return false;
  if (f.now && !neededNow(r)) return false;
  if (f.kind === 'quest' && !r.needs.some((n) => n.kind === 'quest' || n.kind === 'story')) return false;
  if (f.kind === 'hideout' && !r.needs.some((n) => n.kind === 'hideout')) return false;
  if (f.kind === 'wishlist' && !wishOf(r)) return false;
  if (f.kind === 'keep' && !keepOf(r)) return false;
  if (f.text) {
    const t = f.text.toLowerCase();
    if (!r.name.toLowerCase().includes(t) && !r.shortName.toLowerCase().includes(t) && !r.needs.some((n) => n.for.toLowerCase().includes(t))) return false;
  }
  return true;
}

/** A stash cell: icon on its in-game background, short name top-right, have/need bottom-right. */
function itemCell(r, extra = '') {
  const need = needTotal(r);
  const fir = r.needs.some((n) => counted(n) && n.foundInRaid);
  const count = need > 0 ? `<b class="cnt ${r.have >= need ? 'ok' : r.have > 0 ? 'part' : ''}">${r.have}/${need}</b>` : '';
  const title = `${r.name}\n${r.verdict}`;
  return `<button type="button" class="icell bg-${esc(r.bg || 'default')} ${itemPinned === r.id ? 'on' : ''} ${extra}" data-item="${esc(r.id)}" title="${esc(title)}">
    ${r.icon ? `<img src="${esc(r.icon)}" alt="" loading="lazy">` : ''}
    <span class="sn">${esc(r.shortName)}</span>${count}${fir ? '<i class="fir" title="Needed found in raid"></i>' : ''}
  </button>`;
}

/** The inspect panel: verdict, prices, what needs it, and wishlist / lock counts. */
function itemPanel(r, { close = false, check = null } = {}) {
  const need = needTotal(r);
  const priceRows = [
    r.fleaBanned ? ['Flea', 'Banned on the flea'] : r.flea ? ['Flea (24 h avg)', rub(r.flea)] : null,
    r.trader ? [r.trader, rub(r.traderPrice)] : ['Traders', "Won't buy it"],
    r.width * r.height > 1 ? [`Per slot (${r.width}×${r.height})`, rub(r.perSlot)] : null,
  ].filter(Boolean);
  const needs = r.needs.filter((n) => n.kind !== 'wishlist' && n.kind !== 'keep');
  const haveLine = need > 0
    ? `You have <b>${r.have}</b>. Needed: <b>${r.needNow}</b> now${r.needLater ? `, <b>${r.needLater}</b> later` : ''}.`
    : `You have <b>${r.have}</b>.`;
  return `<div class="insp v-${esc(r.verdictKind)}">
    <header class="insp-head"><span class="insp-name">${esc(r.name)}</span>${close ? '<button type="button" class="insp-x" data-close aria-label="Close">✕</button>' : ''}</header>
    <div class="insp-top">
      <span class="icell big bg-${esc(r.bg || 'default')}">${r.icon ? `<img src="${esc(r.icon)}" alt="">` : ''}<span class="sn">${esc(r.shortName)}</span></span>
      <div class="insp-verdict">
        <b class="vword">${VERDICT[r.verdictKind] ?? r.verdictKind}</b>
        <span>${esc(r.verdict.replace(/^(Keep for later|Keep|Spare):\s*/, ''))}</span>
      </div>
    </div>
    <dl class="prices">${priceRows.map(([k, v]) => `<dt>${esc(k)}</dt><dd>${esc(v)}</dd>`).join('')}</dl>
    <p class="insp-have">${haveLine}</p>
    ${needs.length ? `<ul class="needs">${needs.slice(0, 8).map((n) => `<li class="${n.now ? 'now' : ''}">
        <span class="nk ${esc(n.kind)}">${NEED_KIND[n.kind] ?? esc(n.kind)}</span>
        <span class="nf" ${n.taskId ? `data-card="${esc(n.taskId)}"` : ''}>${esc(n.for)}</span>
        <span class="nc">×${n.count}${n.anyOf > 1 ? `<small> any of ${n.anyOf}</small>` : ''}</span>
        ${n.foundInRaid ? '<span class="tag fir" title="Must be found in raid">FIR</span>' : '<span></span>'}
      </li>`).join('')}${needs.length > 8 ? `<li class="more">+${needs.length - 8} more</li>` : ''}</ul>` : ''}
    <div class="insp-acts">
      ${counter('Wishlist', 'wish', r.id, wishOf(r))}
      ${counter('Locked', 'keep', r.id, keepOf(r))}
    </div>
    ${check ? `<p class="insp-how">${esc(checkHow(check))}</p>` : ''}
  </div>`;
}

const counter = (label, kind, id, n) => `<span class="counter"><span>${label}</span>
  <button type="button" class="btn small" data-${kind}="${esc(id)}" data-v="${n - 1}" ${n <= 0 ? 'disabled' : ''} aria-label="${label} one less">−</button>
  <b>${n}</b>
  <button type="button" class="btn small" data-${kind}="${esc(id)}" data-v="${n + 1}" aria-label="${label} one more">+</button></span>`;

function checkHow(c) {
  const how = c.how === 'name' ? 'read its name' : c.how === 'label' ? `read the label "${c.text}"` : `nearest label "${c.text}"`;
  return `${ago(c.at)}: ${how}, ${c.seconds.toFixed(1)} s`;
}

function wireCounters(root) {
  for (const b of $$('[data-wish]', root)) b.addEventListener('click', () => api.post(`/api/wishlist/${b.dataset.wish}`, { value: Math.max(0, parseInt(b.dataset.v, 10)) }).then(() => refreshItemLookup(b.dataset.wish)));
  for (const b of $$('[data-keep]', root)) b.addEventListener('click', () => api.post(`/api/keep/${b.dataset.keep}`, { value: Math.max(0, parseInt(b.dataset.v, 10)) }).then(() => refreshItemLookup(b.dataset.keep)));
}

async function refreshItemLookup(id) {
  if (itemLookup?.id === id) itemLookup = await api.get(`/api/items/${id}/report`).catch(() => itemLookup);
  if (itemPop.report?.id === id) {
    itemPop.report = await api.get(`/api/items/${id}/report`).catch(() => itemPop.report);
    drawItemPop();
  }
}

function findReport(id) {
  return itemsData?.items.find((r) => r.id === id)
    ?? itemChecks.find((c) => c.report?.id === id)?.report
    ?? (itemLookup?.id === id ? itemLookup : null);
}

/** Shows one item on the Keep tab, whether or not anything needs it. */
async function openItem(id) {
  itemLookup = await api.get(`/api/items/${encodeURIComponent(id)}/report`).catch(() => null);
  itemPinned = itemLookup?.id ?? itemPinned;
  go('stash/keep');
}

async function renderItems() {
  const key = routeKey();
  [itemsData, itemChecks] = await Promise.all([api.get('/api/items/needed'), api.get('/api/itemchecks')]);
  const all = itemsData.items;
  const shown = all.filter(itemMatches);
  const now = shown.filter(neededNow);
  const later = shown.filter((r) => !neededNow(r));
  const missingNow = all.filter((r) => neededNow(r) && r.needNow > r.have).length;
  const count = (k) => all.filter((r) => { const f = itemFilter.kind; itemFilter.kind = k; const ok = itemMatches(r); itemFilter.kind = f; return ok; }).length;
  if (!itemPinned || !findReport(itemPinned)) itemPinned = (itemChecks.find((c) => c.report)?.report ?? now[0] ?? later[0])?.id ?? null;
  const pinned = findReport(itemPinned);
  const checkOn = state.settings.itemCheck !== false;

  const ok = show(key, `<div class="items-page">
    <div class="items-main">${stashShell()}
      <div class="items-bar">
        <div class="seg eft" role="group" aria-label="Needed for">
          ${[['all', 'All'], ['quest', 'Quests'], ['hideout', 'Hideout'], ['wishlist', 'Wishlist'], ['keep', 'Locked']].map(([k, l]) =>
            `<button type="button" data-kind="${k}" aria-pressed="${itemFilter.kind === k}">${l}<span class="count">${count(k)}</span></button>`).join('')}
        </div>
        <label class="chk"><input type="checkbox" id="iNow" ${itemFilter.now ? 'checked' : ''}> Needed now</label>
        <label class="chk" title="Hand-ins like &quot;any 15 helmets&quot; list every item they take"><input type="checkbox" id="iAny" ${itemFilter.anyOf ? 'checked' : ''}> "Any of" items</label>
        <input class="search" id="iFind" type="search" placeholder="Find an item or quest" value="${esc(itemFilter.text)}" aria-label="Find an item">
      </div>
      <p class="items-sum"><b>${missingNow}</b> items short for what you can do now.</p>
      <div id="iLookup" class="lookup"></div>

      <section class="grid-sec">
        <h2 class="strip">Last checks <small>${checkOn ? 'Shift + click an item in Tarkov' : 'Item check is off (Progress, Settings)'}</small></h2>
        ${itemChecks.length
          ? `<div class="cells">${itemChecks.slice(0, 16).map((c) => c.report ? itemCell(c.report, 'checked') : `<span class="icell miss" title="${esc(c.error ?? '')}">?</span>`).join('')}</div>`
          : `<p class="note">Nothing checked yet. In Tarkov, hold <kbd>Shift</kbd> and click an item in your stash, a trader or a container: it shows up here and pops up on this screen. Tarkov needs to run borderless or windowed.</p>`}
      </section>
      <section class="grid-sec">
        <h2 class="strip">Needed now <small>${now.length}</small></h2>
        ${now.length ? `<div class="cells">${now.map((r) => itemCell(r)).join('')}</div>` : '<p class="note">Nothing here with these filters.</p>'}
      </section>
      <section class="grid-sec">
        <h2 class="strip">Later <small>${later.length}</small></h2>
        ${later.length ? `<div class="cells">${later.map((r) => itemCell(r)).join('')}</div>` : '<p class="note">Nothing here with these filters.</p>'}
      </section>
    </div>
    <aside class="items-side" id="inspect" aria-live="polite">${pinned ? itemPanel(pinned, { check: itemChecks.find((c) => c.report?.id === pinned.id) }) : '<p class="note">Pick an item.</p>'}</aside>
  </div>`);
  if (!ok) return;

  for (const b of $$('[data-kind]', main)) b.addEventListener('click', () => { itemFilter.kind = b.dataset.kind; renderItems(); });
  $('#iNow').addEventListener('change', (e) => { itemFilter.now = e.target.checked; renderItems(); });
  $('#iAny').addEventListener('change', (e) => { itemFilter.anyOf = e.target.checked; renderItems(); });
  const find = $('#iFind');
  find.addEventListener('input', () => {
    itemFilter.text = find.value.trim();
    clearTimeout(itemFindTimer);
    itemFindTimer = setTimeout(async () => {
      if (routeKey() !== 'stash/keep') return;
      await renderItems();
      const box = $('#iFind');
      if (!box) return;
      box.focus();
      box.setSelectionRange(box.value.length, box.value.length);
      itemSearch();
    }, 300);
  });
  if (itemFilter.text) itemSearch();
  wireItemCells(main);
  wireCounters($('#inspect'));
}
let itemFindTimer = null;

// Any item, needed or not: look it up to see its price or put it on the wishlist.
async function itemSearch() {
  const box = $('#iLookup');
  if (!box || itemFilter.text.length < 2) return;
  const found = await api.get(`/api/items/search?q=${encodeURIComponent(itemFilter.text)}`).catch(() => []);
  if (!$('#iLookup')) return;
  box.innerHTML = found.length
    ? `<span class="sub">Any item:</span>${found.map((i) => `<button type="button" class="lk" data-look="${esc(i.id)}">${tile(i.iconLink, i.bg, null, i.name, 'short')}<span>${esc(i.name)}</span></button>`).join('')}`
    : '';
  for (const b of $$('[data-look]', box)) b.addEventListener('click', async () => {
    itemLookup = await api.get(`/api/items/${b.dataset.look}/report`);
    itemPinned = itemLookup.id;
    showInspect(itemLookup);
  });
}

function showInspect(r, preview = false) {
  const side = $('#inspect');
  if (!side || !r) return;
  side.innerHTML = itemPanel(r, { check: itemChecks.find((c) => c.report?.id === r.id) });
  side.classList.toggle('preview', preview);
  wireCounters(side);
}

function wireItemCells(root) {
  for (const c of $$('.icell[data-item]', root)) {
    c.addEventListener('click', () => {
      itemPinned = c.dataset.item;
      for (const o of $$('.icell.on', main)) o.classList.remove('on');
      for (const o of $$(`.icell[data-item="${CSS.escape(itemPinned)}"]`, main)) o.classList.add('on');
      showInspect(findReport(itemPinned));
    });
    c.addEventListener('mouseenter', () => showInspect(findReport(c.dataset.item), c.dataset.item !== itemPinned));
    c.addEventListener('mouseleave', () => showInspect(findReport(itemPinned)));
  }
}

// ---------- the pop-up after a Shift + click in game ----------

const itemPop = { report: null, check: null, timer: null, el: null };

async function onItemCheck() {
  itemChecks = await api.get('/api/itemchecks').catch(() => itemChecks);
  const c = itemChecks[0];
  if (!c) return;
  itemPop.check = c;
  itemPop.report = c.report;
  if (c.report) itemPinned = c.report.id;
  drawItemPop();
  if (routeKey() === 'stash/keep') scheduleRender(['stash']);
}

function drawItemPop() {
  if (!itemPop.el) {
    itemPop.el = document.createElement('div');
    itemPop.el.className = 'itempop';
    itemPop.el.setAttribute('role', 'status');
    document.body.append(itemPop.el);
    itemPop.el.addEventListener('mouseenter', () => clearTimeout(itemPop.timer));
    itemPop.el.addEventListener('mouseleave', () => hideItemPopLater());
  }
  const c = itemPop.check;
  itemPop.el.innerHTML = itemPop.report
    ? itemPanel(itemPop.report, { close: true, check: c })
    : `<div class="insp v-none"><header class="insp-head"><span class="insp-name">Item check</span><button type="button" class="insp-x" data-close aria-label="Close">✕</button></header>
       <p class="insp-have">${esc(c?.error ?? 'No item found.')} Hover the item so its name shows, or click nearer its top-right label.</p></div>`;
  itemPop.el.hidden = false;
  $('[data-close]', itemPop.el)?.addEventListener('click', () => { itemPop.el.hidden = true; });
  wireCounters(itemPop.el);
  hideItemPopLater();
}

function hideItemPopLater() {
  clearTimeout(itemPop.timer);
  itemPop.timer = setTimeout(() => { if (itemPop.el && !itemPop.el.matches(':hover')) itemPop.el.hidden = true; }, 25000);
}

document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && itemPop.el && !itemPop.el.hidden) itemPop.el.hidden = true; });

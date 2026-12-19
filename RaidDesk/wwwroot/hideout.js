'use strict';

// ---------- Hideout: every station, what its next level needs, and what your stash covers ----------

const hideoutOpen = new Set();

const duration = (s) => {
  if (!s) return 'instant';
  const h = Math.floor(s / 3600), m = Math.round((s % 3600) / 60);
  return h ? `${h} h${m ? ` ${m} min` : ''}` : `${m} min`;
};

function reqChips(reqs) {
  return reqs.map((r) => `<span class="req ${r.met === true ? 'met' : r.met === false ? 'unmet' : 'unknown'}"
    title="${r.met === true ? 'Done' : r.met === false ? 'Not yet' : "RaidDesk can't check this"}">${r.met === true ? '✓ ' : r.met === false ? '✕ ' : '? '}${esc(r.text)}</span>`).join('');
}

function levelTiles(items, scanned) {
  return `<div class="tiles">${items.map((i) => {
    const check = scanned && !isMoney(i);
    return tile(i.iconLink, i.bg, check ? `${i.have}/${i.need}` : i.need.toLocaleString(),
      `${i.name}${i.foundInRaid ? ' (found in raid)' : ''}: ${check ? `you have ${i.have}, ` : ''}it takes ${i.need.toLocaleString()}`,
      check ? haveClass(i.have, i.need) : '');
  }).join('')}</div>`;
}

async function renderHideout() {
  const { scanned, stations } = await api.get('/api/hideout');
  const hasScan = !!scanned;
  const built = stations.reduce((n, s) => n + s.level, 0);
  const total = stations.reduce((n, s) => n + s.maxLevel, 0);
  const covered = (l) => l.items.every((i) => isMoney(i) || i.have >= i.need);
  const buildable = stations.filter((s) => s.next && s.ready)
    .sort((a, b) => (hasScan ? (covered(b.next) - covered(a.next)) : 0) || b.unlocks - a.unlocks || a.next.costRub - b.next.costRub);

  const card = (s) => `<div class="hcard ${s.next ? '' : 'maxed'}">
    <div class="top">
      <span class="title">${esc(s.name)}</span>
      <select data-station="${esc(s.id)}" aria-label="${esc(s.name)} built level">${Array.from({ length: s.maxLevel + 1 }, (_, i) =>
        `<option value="${i}" ${s.level === i ? 'selected' : ''}>${i === 0 ? 'Not built' : 'Level ' + i}</option>`).join('')}</select>
    </div>
    ${s.next ? `
      <div class="sub">Next: level ${s.next.level}, ${duration(s.next.seconds)}${s.next.costRub ? `, items worth about ${rub(s.next.costRub)}` : ''}${s.unlocks ? `, opens ${plural(s.unlocks, 'other upgrade')}` : ''}</div>
      ${s.next.requirements.length ? `<div class="reqs">${reqChips(s.next.requirements)}</div>` : ''}
      ${s.next.items.length ? levelTiles(s.next.items, hasScan) : '<p class="note">No items needed.</p>'}
      ${s.later.length ? `<details ${hideoutOpen.has(s.id) ? 'open' : ''} data-open="${esc(s.id)}"><summary>Later levels (${s.later.length})</summary>
        ${s.later.map((l) => `<div class="later"><div class="sub">Level ${l.level}, ${duration(l.seconds)}</div>
          ${l.requirements.length ? `<div class="reqs">${reqChips(l.requirements)}</div>` : ''}
          ${levelTiles(l.items, hasScan)}</div>`).join('')}
      </details>` : ''}`
    : '<p class="note">Fully built.</p>'}
  </div>`;

  // Everything still to collect for all remaining levels, biggest first.
  const all = new Map();
  for (const s of stations) {
    for (const l of [s.next, ...s.later].filter(Boolean)) {
      for (const i of l.items) {
        const key = i.itemId + (i.foundInRaid ? '|fir' : '');
        const cur = all.get(key) ?? { ...i, need: 0 };
        cur.need += i.need;
        all.set(key, cur);
      }
    }
  }
  const remaining = [...all.values()].filter((i) => !isMoney(i)).sort((a, b) => b.need - a.need);

  main.innerHTML = `<div class="page">
    <div class="stash-head">
      <div>
        <h1 class="h" style="font-size:var(--s4)">Hideout</h1>
        <div class="status-line">${built} of ${total} levels built</div>
        <p class="note">The game doesn't log your Hideout, so set each station's level here. ${hasScan ? `Item counts are from your stash scan ${ago(scanned)}.` : 'Scan your stash to see what you already have.'}</p>
      </div>
    </div>
    <section><h2 class="h">Build next<small>requirements met${hasScan ? '; items you already have come first' : ''}</small></h2>
      ${buildable.length ? `<div class="hgrid">${buildable.slice(0, 6).map(card).join('')}</div>` : '<p class="note">Nothing is unlocked to build. Check your trader levels and station levels.</p>'}
    </section>
    <section><h2 class="h">All stations</h2>
      <div class="hgrid">${stations.filter((s) => !buildable.slice(0, 6).includes(s)).map(card).join('')}</div>
    </section>
    <section><h2 class="h">Still to collect<small>for every level you haven't built; these are never suggested for selling</small></h2>
      <div class="tiles wrap">${remaining.map((i) => tile(i.iconLink, i.bg, hasScan ? `${Math.min(i.have, i.need)}/${i.need}` : i.need,
        `${i.name}${i.foundInRaid ? ' (found in raid)' : ''}: ${i.need} for the Hideout${hasScan ? `, you have ${i.have}` : ''}`, hasScan ? haveClass(i.have, i.need) : '')).join('')}</div>
    </section>
  </div>`;

  for (const sel of $$('select[data-station]', main)) {
    sel.addEventListener('change', () => api.post(`/api/hideout/${sel.dataset.station}`, { value: parseInt(sel.value, 10) }));
  }
  for (const d of $$('details[data-open]', main)) {
    d.addEventListener('toggle', () => { if (d.open) hideoutOpen.add(d.dataset.open); else hideoutOpen.delete(d.dataset.open); });
  }
}

'use strict';

// ---------- The search box in the top bar: any quest, item or key. Press / to jump to it. ----------

const finder = { hits: [], at: 0, timer: null, asked: 0 };
const findBox = $('#find');
const findList = $('#findList');

function closeFinder() {
  clearTimeout(finder.timer);
  finder.asked++; // an answer still on its way must not reopen the list
  findList.hidden = true;
  findBox.setAttribute('aria-expanded', 'false');
  findBox.removeAttribute('aria-activedescendant');
}

async function runFinder() {
  const q = findBox.value.trim();
  if (q.length < 2) { closeFinder(); return; }
  const ask = ++finder.asked;
  const r = await api.get(`/api/search?q=${encodeURIComponent(q)}`).catch(() => null);
  if (ask !== finder.asked) return;
  finder.hits = r ? [...r.quests.map((x) => ({ ...x, quest: true })), ...r.items] : [];
  finder.at = 0;
  drawFinder(r ? 'Nothing by that name.' : 'Couldn’t search. Game data may still be loading.');
}

function drawFinder(none = '') {
  findList.innerHTML = finder.hits.map((h, i) => `<div class="find-row ${i === finder.at ? 'on' : ''}" role="option" id="hit${i}" data-hit="${i}" aria-selected="${i === finder.at}">
    ${h.quest ? `<span class="state ${h.status}">${STATE_LABEL[h.status]}</span>` : tile(h.iconLink, h.bg, '', h.name, 'short')}
    <span class="grow">${esc(h.name)}</span><span class="sub">${h.quest ? esc(h.trader) : h.isKey ? 'Key' : 'Item'}</span></div>`).join('') || `<p class="note">${none}</p>`;
  findList.hidden = false;
  findBox.setAttribute('aria-expanded', 'true');
  if (finder.hits.length) findBox.setAttribute('aria-activedescendant', `hit${finder.at}`);
}

function openHit(h) {
  if (!h) return;
  closeFinder();
  findBox.value = '';
  findBox.blur();
  if (h.quest) go(`quests/${h.id}`); else openItem(h.id);
}

findBox.addEventListener('input', () => { clearTimeout(finder.timer); finder.hits = []; finder.timer = setTimeout(runFinder, 120); });
findBox.addEventListener('focus', () => { if (findBox.value.trim().length > 1) runFinder(); });
findBox.addEventListener('blur', closeFinder);
findBox.addEventListener('keydown', (e) => {
  if (e.key === 'Escape') { findBox.value = ''; findBox.blur(); return; }
  if (findList.hidden || !finder.hits.length) return;
  if (e.key === 'Enter') { e.preventDefault(); openHit(finder.hits[finder.at]); return; }
  const step = { ArrowDown: 1, ArrowUp: -1 }[e.key];
  if (step) { e.preventDefault(); finder.at = (finder.at + step + finder.hits.length) % finder.hits.length; drawFinder(); }
});
// mousedown comes before the box loses focus and closes the list.
findList.addEventListener('mousedown', (e) => {
  e.preventDefault();
  const r = e.target.closest('[data-hit]');
  if (r) openHit(finder.hits[Number(r.dataset.hit)]);
});
document.addEventListener('keydown', (e) => {
  if (e.key !== '/' || e.ctrlKey || e.metaKey || e.altKey || ['INPUT', 'SELECT', 'TEXTAREA'].includes(document.activeElement?.tagName)) return;
  e.preventDefault();
  findBox.focus();
});

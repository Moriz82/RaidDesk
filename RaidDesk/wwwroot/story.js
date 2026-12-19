'use strict';

// ---------- Story: pick an ending, follow its chapters, and see what each choice costs you ----------

const ENDING_ORDER = ['savior', 'survivor', 'debtor', 'fallen'];
const storyView = { tab: 'ending' };

function endingName(story, id) {
  return story.endings?.find((e) => e.id === id)?.name ?? id[0].toUpperCase() + id.slice(1);
}

async function renderStory() {
  const [s, ch] = await Promise.all([api.get('/api/story'), api.get('/api/choices')]);
  const tabs = `<div class="seg" role="group" aria-label="Section">
    <button type="button" data-stab="ending" aria-pressed="${storyView.tab === 'ending'}">Ending and chapters</button>
    <button type="button" data-stab="choices" aria-pressed="${storyView.tab === 'choices'}">Quest choices<span class="count">${ch.choices.length}</span></button>
  </div>`;

  const body = storyView.tab === 'choices' ? choicesBody(ch) : s.available ? endingBody(s) : `<p class="note">The storyline file (GameData\\story.json) is missing, so only quest choices are shown.</p>`;
  main.innerHTML = `<div class="page story">
    <div class="stash-head"><div><h1 class="h" style="font-size:var(--s4)">Story</h1>
      <p class="note">The game doesn't log story progress, so mark chapters and decisions here. Quest choices come from tarkov.dev and update by themselves.</p></div>${tabs}</div>
    ${body}
  </div>`;

  for (const b of $$('[data-stab]', main)) b.addEventListener('click', () => { storyView.tab = b.dataset.stab; renderStory(); });
  for (const b of $$('[data-ending]', main)) b.addEventListener('click', () => api.post('/api/story', { ending: b.dataset.ending }));
  for (const sel of $$('select[data-chapter]', main)) sel.addEventListener('change', () => api.post('/api/story', { chapter: sel.dataset.chapter, status: sel.value || null }));
  for (const sel of $$('select[data-decision]', main)) sel.addEventListener('change', () => api.post('/api/story', { decision: sel.dataset.decision, option: sel.value || null }));
  for (const c of $$('input[data-evidence]', main)) c.addEventListener('change', () => api.post('/api/story', { decision: 'evidence:' + c.dataset.evidence, option: c.checked ? 'have' : null }));
  for (const b of $$('button[data-lockall]', main)) {
    b.addEventListener('click', async () => {
      const list = JSON.parse(b.dataset.lockall);
      for (const [id, n] of list) await api.post(`/api/keep/${id}`, { value: n });
    });
  }
}

function endingBody(s) {
  const story = s.story;
  const p = s.progress;
  const chosen = p.ending;
  const endings = [...(story.endings ?? [])].sort((a, b) => ENDING_ORDER.indexOf(a.id) - ENDING_ORDER.indexOf(b.id));

  // A decision option closes your ending if the data says the ending isn't possible after it.
  const closes = (o) => chosen && Array.isArray(o.endingsStillPossible) && !o.endingsStillPossible.includes(chosen);
  const wanted = (d, o) => {
    const e = story.endings?.find((x) => x.id === chosen);
    return !!e?.choices?.some((c) => c.decision === d.id && c.option === o.id);
  };
  const lost = [];
  for (const c of story.chapters ?? []) {
    for (const d of c.decisions ?? []) {
      const pickedId = p.decisions?.[d.id];
      const picked = d.options?.find((o) => o.id === pickedId);
      if (picked && Array.isArray(picked.endingsStillPossible)) {
        for (const e of ENDING_ORDER) if (!picked.endingsStillPossible.includes(e) && !lost.includes(e)) lost.push(e);
      }
    }
  }

  const picker = `<div class="endings">${endings.map((e) => `<button type="button" class="ending ${chosen === e.id ? 'chosen' : ''} ${lost.includes(e.id) ? 'lost' : ''}" data-ending="${esc(e.id)}" aria-pressed="${chosen === e.id}">
      <span class="name">${esc(e.name)}</span>
      <span class="sum">${esc(e.summary ?? '')}</span>
      ${lost.includes(e.id) ? '<span class="tag bad">closed by a decision you made</span>' : ''}
    </button>`).join('')}
    ${chosen ? '<button type="button" class="ending none" data-ending="none">Undecided</button>' : ''}
  </div>`;

  const ending = endings.find((e) => e.id === chosen);
  const onPath = (c) => !c.optional && (!chosen || !Array.isArray(c.endings) || !c.endings.length || c.endings.includes(chosen));
  const optionalHere = (c) => !!chosen && !!c.optionalFor?.includes(chosen);
  // Same rule as Story.Applies on the server: items can be for some endings only, or depend on a decision.
  // Decisions you haven't marked follow your ending's plan; with no ending picked, everything is shown.
  const planned = { ...Object.fromEntries((ending?.choices ?? []).map((c) => [c.decision, c.option])), ...(p.decisions ?? {}) };
  const applies = (i) => {
    if (!chosen) return true;
    if (Array.isArray(i.endings) && i.endings.length && !i.endings.includes(chosen)) return false;
    const conds = Array.isArray(i.when) ? i.when : i.when ? [i.when] : [];
    return conds.every((w) => {
      const picked = planned[w.decision];
      if (!picked) return !!w.ifUnknown;
      const allowed = [...(w.options ?? []), ...(w.option ? [w.option] : [])];
      return !allowed.length || allowed.includes(picked);
    });
  };
  // Steps written as "[debtor] ..." or "[savior/debtor] ..." belong to those endings; grey out the others.
  const otherBranch = (text) => {
    const m = /^\[([^\]]+)\]/.exec(text);
    if (!chosen || !m) return false;
    const tags = m[1].toLowerCase().split(/[\/,]/).map((t) => t.trim());
    return tags.some((t) => ENDING_ORDER.includes(t)) && !tags.includes(chosen);
  };
  const chapterName = (id) => story.chapters?.find((c) => c.id === id)?.name ?? id;
  const itemText = (i) => `<span title="${esc(i.note ?? '')}">${i.count > 1 ? i.count.toLocaleString() + '× ' : ''}${esc(i.name)}${i.fir ? ' <span class="tag fir">found in raid</span>' : ''}${!chosen && i.endings?.length ? ` <span class="faint">(${esc(i.endings.map((e) => endingName(story, e)).join(', '))})</span>` : ''}</span>`;
  const chapters = [...(story.chapters ?? [])].sort((a, b) => (a.order ?? 0) - (b.order ?? 0));
  const items = s.items ?? [];

  const chapterCard = (c) => {
    const st = p.chapters?.[c.id] ?? '';
    const path = onPath(c);
    return `<div class="chapter ${st} ${path ? '' : 'offpath'}">
      <div class="top"><span class="ord">${c.order ?? ''}</span><span class="title">${esc(c.name)}</span>
        ${!path ? `<span class="tag">${c.optional ? 'optional' : 'not on this path'}</span>` : optionalHere(c) ? '<span class="tag">optional for this ending</span>' : ''}
        <select data-chapter="${esc(c.id)}" aria-label="${esc(c.name)} status">
          <option value="" ${!st ? 'selected' : ''}>Not started</option>
          <option value="active" ${st === 'active' ? 'selected' : ''}>In progress</option>
          <option value="completed" ${st === 'completed' ? 'selected' : ''}>Done</option>
        </select></div>
      ${c.endingRole ? `<div class="sub role">${esc(c.endingRole)}</div>` : ''}
      ${c.unlock || c.giver ? `<div class="sub">${[c.giver ? `From ${esc(c.giver.replace(/\.$/, ''))}` : '', c.unlock ? `Unlocks: ${esc(c.unlock)}` : ''].filter(Boolean).join('. ')}</div>` : ''}
      ${c.objectives?.length ? `<ul class="obj-list">${c.objectives.map((o) => `<li class="${otherBranch(o) ? 'faint' : ''}">${esc(o)}</li>`).join('')}</ul>` : ''}
      ${c.maps?.length ? `<div class="sub">Maps: ${esc(c.maps.join(', '))}</div>` : ''}
      ${(c.items ?? []).filter(applies).length ? `<div class="sub">Bring: ${c.items.filter(applies).map(itemText).join(', ')}</div>` : ''}
      ${(c.decisions ?? []).map((d) => {
        const pickedId = p.decisions?.[d.id] ?? '';
        return `<div class="decision"><div class="q">Decision: ${esc(d.prompt)}</div>
          <div class="opts">${(d.options ?? []).map((o) => `<div class="opt ${wanted(d, o) ? 'want' : ''} ${closes(o) ? 'closes' : ''} ${pickedId === o.id ? 'picked' : ''}">
            <b>${esc(o.text)}</b>
            ${wanted(d, o) ? `<span class="tag ready">needed for ${esc(endingName(story, chosen))}</span>` : ''}
            ${closes(o) ? `<span class="tag bad">closes ${esc(endingName(story, chosen))}</span>` : ''}
            ${o.effects?.length ? `<ul>${o.effects.map((x) => `<li>${esc(x)}</li>`).join('')}</ul>` : ''}
            ${o.locks?.length ? `<div class="sub bad-text">Closes: ${esc(o.locks.join(', '))}</div>` : ''}
            ${Array.isArray(o.endingsStillPossible) ? `<div class="sub">Endings still open after this: ${esc(o.endingsStillPossible.map((e) => endingName(story, e)).join(', ') || 'none')}</div>` : ''}
          </div>`).join('')}</div>
          <label class="sub">What you picked <select data-decision="${esc(d.id)}"><option value="">Not yet</option>${(d.options ?? []).map((o) => `<option value="${esc(o.id)}" ${pickedId === o.id ? 'selected' : ''}>${esc(o.text)}</option>`).join('')}</select></label>
        </div>`;
      }).join('')}
      ${c.rewards?.length ? `<div class="sub">Rewards: ${esc(c.rewards.join(', '))}</div>` : ''}
      ${c.notes?.length ? `<details class="sub"><summary>Where sources disagree</summary><ul class="plain">${c.notes.map((n) => `<li>${esc(n)}</li>`).join('')}</ul></details>` : ''}
      ${c.links?.length ? `<div class="sub">Guides: ${c.links.slice(0, 4).map((u, i) => `<a href="${esc(u)}" target="_blank" rel="noopener">${i + 1}</a>`).join(' ')}</div>` : ''}
    </div>`;
  };

  const scanned = !!state.stash.scannedAt;
  const lockable = items.filter((i) => i.itemId && !isMoney(i));
  const counted = (i) => scanned && i.itemId && !isMoney(i);
  const itemsBlock = items.length ? `<section><h2 class="h">Items for this ending<small>kept as "needed later", never suggested for selling</small></h2>
      <div class="story-items">${items.map((i) => `<div class="si">
        ${i.itemId ? tile(i.iconLink, i.bg, '', i.name, counted(i) ? haveClass(i.have, i.count) : '') : '<span class="tile blank" title="Quest item or a group of items; not in tarkov.dev\'s item list"></span>'}
        <span class="grow"><b>${esc(i.name)}</b>${i.foundInRaid ? ' <span class="tag fir">found in raid</span>' : ''}<span class="sub">${esc(i.for)}</span></span>
        <span class="num">${counted(i) ? `${Math.min(i.have, i.count).toLocaleString()} / ` : ''}${i.count.toLocaleString()}</span>
      </div>`).join('')}</div>
      ${lockable.length ? `<button class="btn small" type="button" data-lockall="${esc(JSON.stringify(Object.entries(lockable.reduce((m, i) => ({ ...m, [i.itemId]: (m[i.itemId] ?? 0) + i.count }), {}))))}">Lock all of these too</button>` : ''}
    </section>` : '';

  // Savior needs 8 of the 9 major evidence items, Debtor any 2. Chapter ones tick when the chapter is done.
  const evidence = story.majorEvidence ?? [];
  const evNeed = chosen === 'savior' ? 8 : chosen === 'debtor' ? 2 : 0;
  const evDone = (e) => (e.fromChapter ? p.chapters?.[e.fromChapter] === 'completed' : p.decisions?.['evidence:' + e.name] === 'have');
  const evHave = evidence.filter(evDone).length;
  const evBlock = evNeed && evidence.length ? `<section><h2 class="h">Major evidence<small>${evHave} of ${evNeed} needed${evHave >= evNeed ? ', enough' : ''}</small></h2>
      <ul class="checks evidence">${evidence.map((e) => `<li class="${evDone(e) ? '' : 'todo'}"><span class="grow">${esc(e.name)}
        <span class="sub">${e.fromChapter ? esc(chapterName(e.fromChapter)) : `no chapter <label><input type="checkbox" data-evidence="${esc(e.name)}" ${evDone(e) ? 'checked' : ''}> I have it</label>`}</span>
        ${e.how ? `<div class="sub">${esc(e.how)}</div>` : ''}</span></li>`).join('')}</ul>
      <p class="note">Ticks come from chapters you mark Done.${chosen === 'debtor' ? ' Hand in exactly 2, then refuse to continue: a 3rd closes Debtor.' : ''}</p>
    </section>` : '';

  const reqBlock = ending ? `<section class="ending-req"><h2 class="h">${esc(ending.name)}: what it takes</h2>
      ${ending.requirements?.length ? `<ul class="checks">${ending.requirements.map((r) => `<li>${esc(r)}</li>`).join('')}</ul>` : ''}
      ${ending.finalSteps?.length ? `<p class="sub">Final steps:</p><ol class="obj-list">${ending.finalSteps.map((r) => `<li>${esc(r)}</li>`).join('')}</ol>` : ''}
      ${ending.afterwards?.length ? `<p class="sub">Afterwards:</p><ul class="plain sub">${ending.afterwards.map((r) => `<li>${esc(r)}</li>`).join('')}</ul>` : ''}
      <p class="sub">${[s.kappaTotal ? `Quests tarkov.dev marks as needed for Kappa: ${s.kappaDone} of ${s.kappaTotal} done.` : '',
        s.lightkeeperTotal ? `Lightkeeper: ${s.lightkeeperDone} of ${s.lightkeeperTotal} done.` : ''].filter(Boolean).join(' ')}</p>
    </section>` : '<p class="note">Pick the ending you want. Chapters off its path are greyed out, and decisions that would close it are marked.</p>';

  return `${picker}
    <div class="story-cols">
      <div>${reqBlock}
        <section><h2 class="h">Chapters${chosen ? `<small>${chapters.filter(onPath).length} on the way to ${esc(endingName(story, chosen))}</small>` : ''}</h2>
          ${chapters.map(chapterCard).join('')}
        </section>
      </div>
      <div>${evBlock}${itemsBlock}
        ${story.notes?.length ? `<section><details class="notes"><summary class="h">Good to know<small>${story.notes.length} notes, mostly where guides disagree</small></summary><ul class="plain">${story.notes.map((n) => `<li>${esc(n)}</li>`).join('')}</ul></details></section>` : ''}
        <section><p class="note">Compiled ${story.asOf ? `on ${esc(story.asOf)} ` : ''}from fan guides and patch notes${story.patch ? ` for patch ${esc(story.patch)}` : ''}; the official wiki couldn't be read. ${esc(story.patchNote ?? '')} Sources:
          ${(story.sources ?? []).slice(0, 8).map((u, i) => `<a href="${esc(u)}" target="_blank" rel="noopener">${i + 1}</a>`).join(' ')}</p></section>
      </div>
    </div>`;
}

function choicesBody(ch) {
  const card = (c) => `<div class="choice ${c.picked ? 'done' : ''}">
    <div class="opts">${c.options.map((o) => `<div class="opt ${c.picked === o.taskId ? 'picked' : ''} ${o.status === 'failed' ? 'failedopt' : ''}">
      <div class="top"><b>${esc(o.name)}</b> <span class="sub">${esc(o.trader)}</span> <span class="state ${o.status}">${STATE_LABEL[o.status] ?? o.status}</span></div>
      ${o.rewards.length ? `<div class="sub">Gives: ${esc(o.rewards.join(', '))}</div>` : ''}
      ${o.opens.length ? `<div class="sub ok-text">Opens: ${esc(o.opens.slice(0, 6).join(', '))}${o.opens.length > 6 ? ` and ${o.opens.length - 6} more` : ''}</div>` : ''}
      ${o.closesCount ? `<div class="sub ${o.closesKappa || o.closesLightkeeper ? 'bad-text' : 'warn-text'}">Picking it fails ${plural(o.closesCount, 'quest')}: ${esc(o.closes.join(', '))}${o.closesCount > o.closes.length ? '…' : ''}
        ${o.closesKappa ? ' <span class="tag bad">a Kappa quest</span>' : ''}${o.closesLightkeeper ? ' <span class="tag bad">a Lightkeeper quest</span>' : ''}</div>` : ''}
    </div>`).join('<div class="or">or</div>')}</div>
  </div>`;

  const open = ch.choices.filter((c) => !c.picked);
  const made = ch.choices.filter((c) => c.picked);
  return `<section><h2 class="h">Choices still open<small>finishing one quest fails the others in its row</small></h2>
      ${open.map(card).join('') || '<p class="note">None left.</p>'}</section>
    ${made.length ? `<section><h2 class="h">Choices you've made</h2>${made.map(card).join('')}</section>` : ''}
    ${ch.dialogue.length ? `<section><h2 class="h">Unlocked through a trader conversation</h2>
      <p class="note">These appear only after a particular answer in a trader dialogue. tarkov.dev doesn't say which answer.</p>
      ${ch.dialogue.map((d) => `<div class="line"><span class="grow">${esc(d.name)} <span class="sub">${esc(d.trader)}${d.traders.length ? `, talk to ${esc(d.traders.join(', '))}` : ''}</span></span><span class="state ${d.status}">${STATE_LABEL[d.status] ?? d.status}</span></div>`).join('')}
    </section>` : ''}
    ${ch.hiddenCounterQuests ? `<p class="note">${plural(ch.hiddenCounterQuests, 'quest')} also depend on hidden story counters the game keeps; RaidDesk can't see those, so they show as startable once their other requirements are met.</p>` : ''}`;
}

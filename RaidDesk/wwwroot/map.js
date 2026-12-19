'use strict';

// ---------- Map: tarkov.dev's drawn maps, you on them, and a route for this raid ----------
// Loaded after app.js and shares its helpers ($, esc, api, state, main, mapId, maps, ...).

let mapData = null;            // /api/map/{id}: markers and objectives
let mapArt = null;             // /api/mapart/{id}: tarkov.dev's picture and how it lines up (null = none)
let cam = null;                // current view box {x, y, w, h}
let camFor = null;             // map the view box belongs to
let follow = true;             // keep you centred when a new position arrives
let floorPick = 'auto';        // 'auto', 'base' or a layer index
let routeStart = null;         // {x, z} you clicked as a start point
let pickingStart = false;
let P = null;                  // game (x, z) -> map units
let U = null;                  // map units -> game (x, z)

const LAYERS = [
  ['route', 'Route'], ['quests', 'Active quests'], ['startable', 'Quests you can start'], ['extracts', 'Extracts'],
  ['scav', 'Scav extracts'], ['transits', 'Transits'], ['labels', 'Area names'], ['hazards', 'Mines and snipers'],
  ['switches', 'Switches'], ['locks', 'Locked doors'], ['spawns', 'PMC spawns'], ['btr', 'BTR stops'],
  ['guns', 'Mounted guns'], ['containers', 'Loot containers'],
];
const mapLayers = Object.assign(
  { route: true, quests: true, startable: false, extracts: true, scav: false, transits: true, labels: true, hazards: true, switches: true, locks: false, spawns: false, btr: true, guns: false, containers: false },
  JSON.parse(localStorage.getItem('rd.layers') || '{}'));
// Map id -> { off: [ids], on: [ids], extract: name | '' }. Running quests are in the raid plan unless you untick
// them (off); ones you haven't started only when you tick them (on). Shared with the Now page's checkboxes.
const routePicks = JSON.parse(localStorage.getItem('rd.route') || '{}');
const saveLayers = () => localStorage.setItem('rd.layers', JSON.stringify(mapLayers));
const saveRoute = () => localStorage.setItem('rd.route', JSON.stringify(routePicks));

function pickFor(id) {
  const p = (routePicks[id] ??= { off: [], on: [], extract: '' });
  if (p.tasks !== undefined) { p.on = p.tasks ?? []; delete p.tasks; } // older saves listed the ticked quests
  p.off ??= [];
  p.on ??= [];
  return p;
}
const isPicked = (pick, taskId, status) => (status === 'active' ? !pick.off.includes(taskId) : pick.on.includes(taskId));
function setPicked(pick, taskId, status, yes) {
  const list = status === 'active' ? pick.off : pick.on;
  const want = status === 'active' ? !yes : yes;
  const i = list.indexOf(taskId);
  if (want && i < 0) list.push(taskId);
  if (!want && i >= 0) list.splice(i, 1);
}

// Loot containers worth showing by themselves; the rest are grouped as "other".
const CONTAINER_GROUPS = [
  ['safe', /safe/i], ['pc', /pc-block|computer/i], ['jacket', /jacket/i], ['weapon', /weapon-box|weapon-crate|grenade/i],
  ['medical', /med|medcase/i], ['tech', /toolbox|technical|drawer/i], ['cash', /cash-register/i], ['other', /./],
];

async function loadArt(id) {
  try {
    const r = await fetch(`/api/mapart/${id}`);
    return r.status === 200 ? await r.json() : null;
  } catch {
    return null;
  }
}

// Spawn zones ("sides") and the extracts each can use, from the game's location data (null = not known).
let mapSides = null;
let sidesFor = null;

async function loadSides(id) {
  try {
    const r = await fetch(`/api/map/${encodeURIComponent(id)}/sides`);
    return r.status === 200 ? await r.json() : null;
  } catch {
    return null;
  }
}

async function renderMap() {
  if (!maps.length) await loadMaps();
  const playable = maps.filter((m) => m.playable);
  mapId = mapId ?? state.raid.mapId ?? playable[0]?.id;
  if (!mapId) { main.innerHTML = '<p class="empty">Map data is still loading.</p>'; return; }
  const [m, art, sides] = await Promise.all([
    api.get(`/api/map/${mapId}`),
    mapArt && camFor === mapId ? Promise.resolve(mapArt) : loadArt(mapId),
    mapSides && sidesFor === mapId ? Promise.resolve(mapSides) : loadSides(mapId),
  ]);
  mapData = m;
  mapArt = art;
  mapSides = sides;
  sidesFor = m.id;
  if (camFor !== m.id) { cam = null; camFor = m.id; routeStart = null; floorPick = 'auto'; }
  setProjection();

  const floors = artFloors();
  main.innerHTML = `<div class="mapview">
    <div class="mapwrap" id="mapwrap">
      <div class="mapctl">
        <select id="mapPick" aria-label="Map">${playable.map((x) => `<option value="${esc(x.id)}" ${x.id === m.id ? 'selected' : ''}>${esc(x.name)}</option>`).join('')}</select>
        ${floors.length ? `<div class="seg small" role="group" aria-label="Floor">
          <button type="button" data-floor="auto" aria-pressed="${floorPick === 'auto'}" title="Follow your height from screenshots">Auto</button>
          <button type="button" data-floor="base" aria-pressed="${floorPick === 'base'}">Ground</button>
          ${floors.map((f) => `<button type="button" data-floor="${f.index}" aria-pressed="${String(floorPick) === String(f.index)}">${esc(f.name)}</button>`).join('')}
        </div>` : ''}
        <details class="layers"><summary class="btn">Layers</summary><div class="layer-list">
          ${LAYERS.map(([k, l]) => `<label><input type="checkbox" data-layer="${k}" ${mapLayers[k] ? 'checked' : ''}> ${l}</label>`).join('')}
        </div></details>
      </div>
      <div class="mapzoom">
        <button class="btn" type="button" id="zin" aria-label="Zoom in">+</button>
        <button class="btn" type="button" id="zout" aria-label="Zoom out">−</button>
        <button class="btn" type="button" id="zfit" title="Show the whole map">Fit</button>
        <button class="btn ${follow ? 'on' : ''}" type="button" id="zfollow" aria-pressed="${follow}" title="Keep your marker in the middle">Follow me</button>
      </div>
      <div class="nextstep" id="nextStep" hidden></div>
      <div class="poi" id="poi" hidden></div>
      <svg id="mapsvg" role="img" aria-label="${esc(m.name)} map"><g id="art"></g><g id="floorArt"></g><g id="overlay"></g></svg>
      <div class="maplegend">
        <span><i style="background:var(--flare);border-radius:50%"></i>Extract</span>
        <span><i style="background:var(--ochre);transform:rotate(45deg)"></i>Quest</span>
        <span><i style="background:var(--steel)"></i>Transit</span>
        <span><i style="background:var(--rust)"></i>Danger</span>
        ${mapArt ? `<span class="faint">Map art: ${esc(mapArt.author ?? 'tarkov.dev')} via tarkov.dev</span>` : '<span class="faint">No drawn map for this one; showing an outline.</span>'}
      </div>
    </div>
    <aside class="rail" id="rail"></aside>
  </div>`;

  $('#mapPick').addEventListener('change', (e) => { mapId = e.target.value; renderMap(); });
  for (const b of $$('[data-floor]', main)) b.addEventListener('click', () => { floorPick = b.dataset.floor; for (const x of $$('[data-floor]', main)) x.setAttribute('aria-pressed', x === b); drawFloor(); drawMap(); });
  for (const c of $$('[data-layer]', main)) c.addEventListener('change', () => { mapLayers[c.dataset.layer] = c.checked; saveLayers(); drawMap(); });
  $('#zin').addEventListener('click', () => zoomBy(0.7));
  $('#zout').addEventListener('click', () => zoomBy(1 / 0.7));
  $('#zfit').addEventListener('click', () => { follow = false; syncFollow(); fitAll(); });
  $('#zfollow').addEventListener('click', () => { follow = !follow; syncFollow(); if (follow) centreOnYou(); });
  poiHover = null;
  railFocus = null;
  wirePanZoom();
  wireRail();
  // Photos change the panel's height once they load.
  $('#poi').addEventListener('load', placePoi, true);
  drawArt();
  if (!cam) fitAll(); else applyCam();
  drawMap();
  tick();
}

// ---------- projection: the same maths tarkov.dev's map uses, so markers sit on the drawing ----------

function setProjection() {
  if (mapArt?.transform) {
    const [sx, mx, sy, my] = mapArt.transform;
    const th = ((mapArt.coordinateRotation || 0) * Math.PI) / 180, c = Math.cos(th), s = Math.sin(th);
    P = (x, z) => { const X = x * c - z * s, Y = x * s + z * c; return [sx * X + mx, -sy * Y + my]; };
    U = (px, py) => { const X = (px - mx) / sx, Y = (my - py) / sy; return { x: X * c + Y * s, z: -X * s + Y * c }; };
    return;
  }
  // No drawing: turn the coordinates so north is up, roughly.
  const k = 0.5;
  const th = (((mapData.cardinalRotation || 0) + (mapData.view?.rotationOffset || 0)) * Math.PI) / 180, c = Math.cos(th), s = Math.sin(th);
  const flip = mapData.view?.flipX ? -1 : 1;
  P = (x, z) => { const px = flip * x * k, py = -z * k; return [px * c - py * s, px * s + py * c]; };
  U = (u, v) => { const px = u * c + v * s, py = -u * s + v * c; return { x: (px / k) * flip, z: -py / k }; };
}

function artRect() {
  if (!mapArt?.bounds) return null;
  const [[x1, z1], [x2, z2]] = mapArt.bounds;
  const a = P(x1, z1), b = P(x2, z2);
  return { x: Math.min(a[0], b[0]), y: Math.min(a[1], b[1]), w: Math.abs(a[0] - b[0]), h: Math.abs(a[1] - b[1]) };
}

/** Floors you can switch to: SVG groups on drawn maps, tile sets on tile-only maps. */
function artFloors() {
  if (!mapArt?.layers) return [];
  return mapArt.layers
    .map((l, index) => ({ index, name: l.name, svgLayer: l.svgLayer, tilePath: l.tilePath, extents: l.extents ?? [] }))
    .filter((l) => (mapArt.svgPath ? l.svgLayer : l.tilePath));
}

function svgHref(groups) {
  return `${mapArt.svgPath}?g=${encodeURIComponent(groups)}`;
}

function tilesFor(path) {
  const r = artRect();
  if (!r || !path) return '';
  const z = Math.max(mapArt.minZoom ?? 0, Math.min(mapArt.maxZoom ?? 5, Math.round(Math.log2(2400 / r.w))));
  const k = 2 ** z, size = 256 / k;
  const x0 = Math.floor((r.x * k) / 256), x1 = Math.floor(((r.x + r.w) * k) / 256);
  const y0 = Math.floor((r.y * k) / 256), y1 = Math.floor(((r.y + r.h) * k) / 256);
  const out = [];
  for (let x = x0; x <= x1; x++) {
    for (let y = y0; y <= y1; y++) {
      if (x < 0 || y < 0) continue;
      const href = path.replace('{z}', z).replace('{x}', x).replace('{y}', y);
      out.push(`<image href="${esc(href)}" x="${x * size}" y="${y * size}" width="${size + 0.05}" height="${size + 0.05}" preserveAspectRatio="none"/>`);
    }
  }
  return out.join('');
}

function drawArt() {
  const g = $('#art');
  if (!g) return;
  const r = artRect();
  if (mapArt && r && mapArt.svgPath) {
    g.innerHTML = `<image href="${esc(svgHref(mapArt.svgLayer || 'Ground_Level'))}" x="${r.x}" y="${r.y}" width="${r.w}" height="${r.h}"/>`;
  } else if (mapArt && r && mapArt.tilePath) {
    g.innerHTML = tilesFor(mapArt.tilePath);
  } else {
    // Outline from loot and spawn points.
    const dots = [];
    for (let i = 0; i + 1 < mapData.silhouette.length; i += 2) {
      const [x, y] = P(mapData.silhouette[i], mapData.silhouette[i + 1]);
      dots.push(`<circle cx="${x.toFixed(1)}" cy="${y.toFixed(1)}" r="0.9"/>`);
    }
    g.innerHTML = `<g class="sil">${dots.join('')}</g>`;
  }
  drawFloor();
}

/** Which floor to show: the one you picked, or (Auto) the one your last screenshot height and spot fall in. */
function currentFloor() {
  const floors = artFloors();
  if (!floors.length || floorPick === 'base') return null;
  if (floorPick !== 'auto') return floors.find((f) => String(f.index) === String(floorPick)) ?? null;
  const pos = state.position;
  if (!pos || pos.mapId !== mapData.id) return null;
  return floors.find((f) => f.extents.some((e) => {
    const [lo, hi] = e.height ?? [-1e9, 1e9];
    if (pos.y < lo || pos.y > hi) return false;
    return (e.bounds ?? []).some(([[ax, az], [bx, bz]]) =>
      pos.x >= Math.min(ax, bx) && pos.x <= Math.max(ax, bx) && pos.z >= Math.min(az, bz) && pos.z <= Math.max(az, bz));
  })) ?? null;
}

function drawFloor() {
  const g = $('#floorArt');
  if (!g) return;
  const f = currentFloor();
  const r = artRect();
  const key = f && r ? `${mapData.id}|${f.index}` : '';
  if (g.dataset.key === key) return; // unchanged: don't reload the picture
  g.dataset.key = key;
  $('#art')?.classList.toggle('dim', !!f);
  if (!f || !r) { g.innerHTML = ''; return; }
  g.innerHTML = mapArt.svgPath
    ? `<image href="${esc(svgHref(f.svgLayer))}" x="${r.x}" y="${r.y}" width="${r.w}" height="${r.h}"/>`
    : tilesFor(f.tilePath);
}

// ---------- camera ----------

function svgSize() {
  const svg = $('#mapsvg');
  return svg ? [svg.clientWidth || 800, svg.clientHeight || 600] : [800, 600];
}

function applyCam() {
  const svg = $('#mapsvg');
  if (!svg || !cam) return;
  svg.setAttribute('viewBox', `${cam.x} ${cam.y} ${cam.w} ${cam.h}`);
}

/** Map units per screen pixel, so markers keep their size while zooming. */
function unit() {
  const [w, h] = svgSize();
  return cam ? Math.max(cam.w / w, cam.h / h) : 1;
}

function boundsOf(points) {
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  for (const [x, y] of points) { minX = Math.min(minX, x); maxX = Math.max(maxX, x); minY = Math.min(minY, y); maxY = Math.max(maxY, y); }
  return { x: minX, y: minY, w: maxX - minX, h: maxY - minY };
}

function fitAll() {
  let r = artRect();
  if (!r) {
    const pts = [...mapData.extracts, ...mapData.transits].map((e) => P(e.position.x, e.position.z));
    for (let i = 0; i + 1 < mapData.silhouette.length; i += 2) pts.push(P(mapData.silhouette[i], mapData.silhouette[i + 1]));
    if (!pts.length) pts.push([0, 0], [100, 100]);
    r = boundsOf(pts);
  }
  fitRect(r, 0.04);
}

function fitRect(r, pad) {
  const [w, h] = svgSize();
  const aspect = w / h;
  let cw = r.w * (1 + 2 * pad), ch = r.h * (1 + 2 * pad);
  if (cw / ch > aspect) ch = cw / aspect; else cw = ch * aspect;
  cam = { x: r.x + r.w / 2 - cw / 2, y: r.y + r.h / 2 - ch / 2, w: cw, h: ch };
  applyCam();
  drawMap();
}

function zoomBy(f, cx, cy) {
  if (!cam) return;
  cx ??= cam.x + cam.w / 2;
  cy ??= cam.y + cam.h / 2;
  const full = artRect();
  const minW = full ? full.w / 40 : 5;
  const maxW = full ? full.w * 2.5 : 1e6;
  const nw = Math.min(maxW, Math.max(minW, cam.w * f));
  const k = nw / cam.w;
  cam = { x: cx - (cx - cam.x) * k, y: cy - (cy - cam.y) * k, w: cam.w * k, h: cam.h * k };
  applyCam();
  scheduleOverlay();
}

function centreOnYou() {
  const pos = state.position;
  if (!cam || !pos || pos.mapId !== mapData?.id) return;
  const [x, y] = P(pos.x, pos.z);
  const full = artRect();
  if (full && cam.w > full.w * 0.6) { const k = (full.w * 0.35) / cam.w; cam.w *= k; cam.h *= k; }
  cam.x = x - cam.w / 2;
  cam.y = y - cam.h / 2;
  applyCam();
  drawMap();
}

function syncFollow() {
  const b = $('#zfollow');
  if (b) { b.classList.toggle('on', follow); b.setAttribute('aria-pressed', follow); }
}

function toMap(evt) {
  const svg = $('#mapsvg');
  const pt = svg.createSVGPoint();
  pt.x = evt.clientX;
  pt.y = evt.clientY;
  const p = pt.matrixTransform(svg.getScreenCTM().inverse());
  return [p.x, p.y];
}

let overlayQueued = false;
function scheduleOverlay() {
  if (overlayQueued) return;
  overlayQueued = true;
  requestAnimationFrame(() => { overlayQueued = false; drawOverlay(); });
}

function wirePanZoom() {
  const svg = $('#mapsvg');
  let drag = null;
  svg.addEventListener('wheel', (e) => {
    e.preventDefault();
    const [x, y] = toMap(e);
    zoomBy(e.deltaY > 0 ? 1.2 : 1 / 1.2, x, y);
  }, { passive: false });
  // Hovering a quest spot opens its panel; it follows the pointer and closes when you drag. Clicking one shows its photos big.
  const spotOf = (el) => el?.closest?.('[data-o]') ?? null;
  const keyOf = (n) => `${n.dataset.o}:${n.dataset.s ?? 0}`;
  svg.addEventListener('pointerover', (e) => {
    if (drag) return;
    const n = spotOf(e.target);
    if (!n) return;
    poiAt = [e.clientX, e.clientY];
    if (poiHover?.key !== keyOf(n)) showPoi(n.dataset.o, n.dataset.t, Number(n.dataset.s ?? 0));
  });
  svg.addEventListener('pointerout', (e) => {
    const n = spotOf(e.target);
    if (!n) return;
    const to = spotOf(e.relatedTarget);
    if (to && keyOf(to) === keyOf(n)) return;
    hidePoi();
  });
  svg.addEventListener('pointerdown', (e) => {
    hidePoi();
    if (e.button !== 0) return;
    drag = { sx: e.clientX, sy: e.clientY, cam: { ...cam }, moved: false, spot: spotOf(e.target) };
    try { svg.setPointerCapture(e.pointerId); } catch { /* a pointer the browser no longer tracks */ }
  });
  svg.addEventListener('pointermove', (e) => {
    if (poiHover && !drag) { poiAt = [e.clientX, e.clientY]; placePoi(); }
    if (!drag) return;
    const dx = e.clientX - drag.sx, dy = e.clientY - drag.sy;
    if (Math.abs(dx) + Math.abs(dy) > 4) drag.moved = true;
    if (!drag.moved) return;
    const u = unit();
    cam = { ...drag.cam, x: drag.cam.x - dx * u, y: drag.cam.y - dy * u };
    applyCam();
    if (follow) { follow = false; syncFollow(); }
  });
  svg.addEventListener('pointerup', (e) => {
    const wasDrag = drag?.moved;
    const spot = drag?.spot;
    drag = null;
    if (wasDrag) { scheduleOverlay(); return; }
    if (spot && !pickingStart) { spotPhotos(spot.dataset.o, spot.dataset.t, Number(spot.dataset.s ?? 0)); return; }
    if (pickingStart) {
      const [x, y] = toMap(e);
      routeStart = U(x, y);
      pickingStart = false;
      $('#mapwrap')?.classList.remove('picking');
      drawMap();
    }
  });
  svg.addEventListener('dblclick', (e) => { const [x, y] = toMap(e); zoomBy(0.5, x, y); });
  new ResizeObserver(() => { if (cam) { const [w, h] = svgSize(); cam.h = cam.w * (h / w); applyCam(); scheduleOverlay(); } }).observe(svg);
}

// ---------- route: the quests you tick, in a sensible order, ending at an extract ----------

const dist = (a, b) => Math.hypot(a.x - b.x, a.z - b.z);

function routePick() {
  return pickFor(mapData.id);
}

/** Quests with spots on this map: active ones first, then ones you can start. */
function mapQuests() {
  const seen = new Map();
  for (const o of mapData.objectives) {
    if (!seen.has(o.taskId)) seen.set(o.taskId, { id: o.taskId, name: o.task, trader: o.trader, status: o.status, percent: o.percent, image: o.image, objectives: new Set() });
    seen.get(o.taskId).objectives.add(o.objectiveId);
  }
  return [...seen.values()].sort((a, b) => (a.status === b.status ? a.name.localeCompare(b.name) : a.status === 'active' ? -1 : 1));
}

function selectedTasks() {
  const pick = routePick();
  return new Set(mapQuests().filter((q) => isPicked(pick, q.id, q.status)).map((q) => q.id));
}

function pmcExtracts() {
  const mine = mapData.extracts.filter((e) => e.kind !== 'scav');
  return mine.length ? mine : mapData.extracts;
}

// ---------- spawn side: which extracts you can use depends on where you spawned (on most maps) ----------

/** Where you spawned: your first screenshot this raid, else the start you set on the map. */
function spawnPoint() {
  const s = state.spawn, raid = state.raid;
  if (s && s.mapId === mapData.id && raid.mapId === mapData.id && RAIDING.includes(raid.phase)) {
    const start = raid.startedAt ?? raid.loadingAt;
    const mins = start ? Math.max(0, Math.round((new Date(s.at) - new Date(start)) / 60000)) : null;
    return { x: s.x, z: s.z, from: 'screenshot', mins };
  }
  if (routeStart) return { x: routeStart.x, z: routeStart.z, from: 'start' };
  return null;
}

/** Your spawn zone: the zone most of the 5 nearest PMC spawns belong to. Null when not known, or the map has one zone. */
function spawnZone() {
  if (!mapSides || mapSides.zones.length < 2) return null;
  const p = spawnPoint();
  if (!p) return null;
  const near = mapSides.spawns.map((s) => ({ s, d: Math.hypot(s.x - p.x, s.z - p.z) })).sort((a, b) => a.d - b.d).slice(0, 5);
  if (!near.length || near[0].d > 250) return null;
  const votes = new Map();
  for (const { s, d } of near) votes.set(s.zone, (votes.get(s.zone) ?? 0) + 1 / (10 + d));
  return { ...p, zone: [...votes].sort((a, b) => b[1] - a[1])[0][0] };
}

/** The spawn zones that can use an extract, or null when the game data doesn't list it. */
const extractZones = (e) => mapSides?.extracts.find((x) => x.name === e.name)?.zones ?? null;

/** true: open from your spawn. false: not from your spawn. null: not known. */
function extractOpen(e, zone = spawnZone()) {
  if (!zone || e.kind === 'scav') return null;
  const zs = extractZones(e);
  return zs ? zs.includes(zone.zone) : null;
}

/** Extracts the route may end at: the ones open from your spawn (or not known), else all of yours. */
function routeExtracts(zone = spawnZone()) {
  const open = pmcExtracts().filter((e) => extractOpen(e, zone) !== false);
  return open.length ? open : pmcExtracts();
}

/** Orders the stops: nearest-first from the start, then untangled (2-opt), finishing at the extract. */
function planRoute() {
  const chosen = selectedTasks();
  const groups = new Map();
  for (const o of mapData.objectives) {
    if (!chosen.has(o.taskId)) continue;
    // Several spots for one objective are alternatives: any one of them will do.
    (groups.get(o.objectiveId) ?? groups.set(o.objectiveId, []).get(o.objectiveId)).push({ ...o, x: o.position.x, z: o.position.z });
  }
  const pos = state.position && state.position.mapId === mapData.id ? { x: state.position.x, z: state.position.z } : null;
  const start = routeStart ?? pos;
  const pick = routePick();
  const zone = spawnZone();
  // The extract you chose, unless it isn't open from where you spawned: then the nearest open one.
  const chosenExit = pick.extract ? mapData.extracts.find((e) => e.name === pick.extract) : null;
  const closedPick = chosenExit && extractOpen(chosenExit, zone) === false ? chosenExit : null;
  const fixedExit = closedPick ? null : chosenExit;
  const nearest = (p) => nearestExtract(p, zone);

  let left = [...groups.values()];
  if (!left.length) {
    const exit = fixedExit ?? (start ? nearest(start) : null);
    return { start, stops: [], exit, closedPick, zone, length: start && exit ? dist(start, { x: exit.position.x, z: exit.position.z }) : 0 };
  }

  const build = (from) => {
    const stops = [];
    let cur = from, rest = [...left];
    while (rest.length) {
      let best = null;
      for (const [gi, g] of rest.entries()) {
        for (const s of g) {
          const d = cur ? dist(cur, s) : 0;
          if (!best || d < best.d) best = { d, gi, s };
        }
      }
      stops.push(best.s);
      cur = best.s;
      rest.splice(best.gi, 1);
    }
    return stops;
  };

  let stops;
  if (start) stops = build(start);
  else {
    // No start known: try each spot as the first and keep the shortest.
    let bestLen = Infinity;
    for (const g of left) for (const s of g) {
      const others = left.filter((x) => x !== g);
      const saved = left; left = others;
      const tail = build(s);
      left = saved;
      const cand = [s, ...tail];
      const len = pathLength(null, cand, null);
      if (len < bestLen) { bestLen = len; stops = cand; }
    }
  }

  const exitFor = (list) => fixedExit ?? nearest(list[list.length - 1]);
  let exit = exitFor(stops);
  stops = untangle(start, stops, exit ? { x: exit.position.x, z: exit.position.z } : null);
  exit = exitFor(stops);
  return { start, stops, exit, closedPick, zone, length: pathLength(start, stops, exit ? { x: exit.position.x, z: exit.position.z } : null) };
}

function nearestExtract(p, zone = spawnZone()) {
  let best = null;
  for (const e of routeExtracts(zone)) {
    const d = dist(p, { x: e.position.x, z: e.position.z });
    if (!best || d < best.d) best = { d, e };
  }
  return best?.e ?? null;
}

function pathLength(start, stops, end) {
  const pts = [start, ...stops, end].filter(Boolean);
  let len = 0;
  for (let i = 1; i < pts.length; i++) len += dist(pts[i - 1], pts[i]);
  return len;
}

function untangle(start, stops, end) {
  let best = stops.slice();
  let bestLen = pathLength(start, best, end);
  let improved = true;
  for (let guard = 0; improved && guard < 50; guard++) {
    improved = false;
    for (let i = 0; i < best.length - 1; i++) {
      for (let k = i + 1; k < best.length; k++) {
        const cand = best.slice(0, i).concat(best.slice(i, k + 1).reverse(), best.slice(k + 1));
        const len = pathLength(start, cand, end);
        if (len + 0.01 < bestLen) { best = cand; bestLen = len; improved = true; }
      }
    }
  }
  return best;
}

/** "ahead", "left", ... from where you were facing on your last screenshot. */
function relativeTurn(pos, target) {
  const yaw = ((pos.yaw + (mapData.headingOffset || 0)) * Math.PI) / 180;
  const fx = Math.sin(yaw), fz = Math.cos(yaw);
  const tx = target.x - pos.x, tz = target.z - pos.z;
  const ang = (Math.atan2(fx * tz - fz * tx, fx * tx + fz * tz) * 180) / Math.PI; // + = to your left
  const a = Math.abs(ang);
  if (a < 25) return 'ahead';
  if (a > 150) return 'behind you';
  const side = ang > 0 ? 'left' : 'right';
  return a < 70 ? `ahead-${side}` : a < 115 ? `to your ${side}` : `behind, ${side}`;
}

// ---------- drawing ----------

function drawMap() {
  if (!$('#mapsvg') || !mapData) return;
  drawFloor();
  drawOverlay();
  drawRail();
}

function drawOverlay() {
  const g = $('#overlay');
  if (!g || !mapData || !cam) return;
  const m = mapData;
  const u = unit();
  const font = 13 * u, r = 5 * u;
  const parts = [];
  const label = (x, y, text, cls = '', size = font) =>
    `<text class="lbl ${cls}" x="${x + r * 1.6}" y="${y + size / 3}" font-size="${size}" stroke-width="${size / 4}">${esc(text)}</text>`;

  if (mapLayers.labels && mapArt?.labels) {
    for (const l of mapArt.labels) {
      const [x, y] = P(l.position[0], l.position[1]);
      const size = font * 1.05 * ((l.size ?? 100) / 100);
      parts.push(`<text class="area" x="${x}" y="${y}" font-size="${size}" stroke-width="${size / 5}" text-anchor="middle" transform="rotate(${l.rotation ?? 0} ${x} ${y})">${esc(l.text.toUpperCase())}</text>`);
    }
  }

  if (mapLayers.containers) {
    for (const c of m.containers) {
      const [x, y] = P(c.position.x, c.position.z);
      const grp = CONTAINER_GROUPS.find(([, rx]) => rx.test(c.kind))[0];
      parts.push(`<rect class="rd-loot ${grp}" x="${x - r * 0.6}" y="${y - r * 0.6}" width="${r * 1.2}" height="${r * 1.2}"><title>${esc(c.name)}</title></rect>`);
    }
  }
  if (mapLayers.spawns) {
    for (const s of m.spawns.filter((s) => s.sides.includes('pmc') || s.sides.includes('all'))) {
      const [x, y] = P(s.position.x, s.position.z);
      parts.push(`<circle class="rd-spawn" cx="${x}" cy="${y}" r="${r * 0.8}"><title>PMC spawn</title></circle>`);
    }
  }
  if (mapLayers.hazards) {
    for (const h of m.hazards) {
      if (h.outline?.length > 2) {
        const pts = h.outline.map((p) => P(p.x, p.z).join(',')).join(' ');
        parts.push(`<polygon class="rd-hazard" points="${pts}" stroke-width="${u * 1.5}"><title>${esc(h.name)}</title></polygon>`);
      }
      const [x, y] = P(h.position.x, h.position.z);
      parts.push(label(x, y, h.name === 'minefield' ? 'Mines' : h.name === 'sniper' ? 'Sniper zone' : h.name, 'danger', font * 0.85));
    }
  }
  if (mapLayers.locks) {
    for (const l of m.locks) {
      const [x, y] = P(l.position.x, l.position.z);
      parts.push(`<rect class="rd-lock" x="${x - r * 0.7}" y="${y - r * 0.7}" width="${r * 1.4}" height="${r * 1.4}" rx="${r * 0.3}"><title>${esc(l.key)}${l.needsPower ? ' (needs power)' : ''}</title></rect>`);
    }
  }
  if (mapLayers.switches) {
    for (const s of m.switches) {
      const [x, y] = P(s.position.x, s.position.z);
      parts.push(`<circle class="rd-switch" cx="${x}" cy="${y}" r="${r * 0.8}" stroke-width="${u * 1.5}"><title>Switch: ${esc(s.name)}</title></circle>`);
    }
  }
  if (mapLayers.btr) {
    for (const b of m.btrStops) {
      const [x, y] = P(b.position.x, b.position.z);
      parts.push(`<rect class="rd-btr" x="${x - r}" y="${y - r * 0.6}" width="${r * 2}" height="${r * 1.2}"><title>BTR stop ${esc(b.name)}</title></rect>`);
    }
  }
  if (mapLayers.guns) {
    for (const s of m.guns) {
      const [x, y] = P(s.position.x, s.position.z);
      parts.push(`<circle class="rd-gun" cx="${x}" cy="${y}" r="${r * 0.7}"><title>Mounted gun</title></circle>`);
    }
  }

  const route = mapLayers.route ? planRoute() : null;
  lastRoute = route;
  const routeIds = new Set(route?.stops.map((s) => s.objectiveId) ?? []);
  const chosen = selectedTasks();
  const objectiveShown = (o) => (o.status === 'active' ? mapLayers.quests : mapLayers.startable) || chosen.has(o.taskId) || routeIds.has(o.objectiveId);
  const labelled = new Set();
  // Quests left out of the raid plan stay on the map, greyed out and drawn underneath the ones you picked.
  const shown = m.objectives.filter(objectiveShown).sort((a, b) => chosen.has(a.taskId) - chosen.has(b.taskId));
  for (const o of shown) {
    const off = !chosen.has(o.taskId);
    // No <title> tooltip: hovering opens the spot's panel (what to do here, with the wiki's photo).
    const tag = `data-o="${esc(o.objectiveId)}" data-t="${esc(o.taskId)}" data-s="${o.spot ?? 0}"`;
    const cls = `${o.status === 'active' ? '' : 'startable'}${off ? ' off' : ''}`;
    if (o.outline && o.outline.length > 2) {
      const pts = o.outline.map((p) => P(p.x, p.z).map((n) => n.toFixed(2)).join(',')).join(' ');
      parts.push(`<polygon class="rd-zone ${cls}" ${tag} stroke-width="${u * 1.5}" points="${pts}"></polygon>`);
    }
    const [x, y] = P(o.position.x, o.position.z);
    // A wider invisible ring makes the small diamond easy to hover.
    parts.push(`<circle class="rd-hit" ${tag} cx="${x}" cy="${y}" r="${r * 2.2}"></circle>`);
    parts.push(`<rect class="rd-obj ${cls}" ${tag} x="${x - r * 0.75}" y="${y - r * 0.75}" width="${r * 1.5}" height="${r * 1.5}" transform="rotate(45 ${x} ${y})"></rect>`);
    const key = `${o.task}|${Math.round(x / (r * 6))}|${Math.round(y / (r * 6))}`;
    if (!labelled.has(key) && !routeIds.has(o.objectiveId)) {
      labelled.add(key);
      parts.push(label(x, y, o.task, off ? 'quest off' : 'quest', font * 0.85).replace('<text ', `<text ${tag} `));
    }
  }

  // Places where doing the thing fails a quest (Hot Wheels: marking wheels on Customs). Red crosses, never route stops.
  if (mapLayers.quests) {
    const s = r * 0.9;
    for (const t of m.traps ?? []) {
      const [x, y] = P(t.position.x, t.position.z);
      parts.push(`<g class="rd-trap"><title>${esc(`${t.task}: ${t.text}`)}</title><circle cx="${x}" cy="${y}" r="${s * 1.5}"/><path d="M${x - s} ${y - s}L${x + s} ${y + s}M${x + s} ${y - s}L${x - s} ${y + s}" stroke-width="${u * 2.2}"/></g>`);
    }
  }

  // Extracts open from your spawn are drawn bigger; the ones you can't use from there are greyed out.
  const zone = route ? route.zone : spawnZone();
  for (const e of m.extracts) {
    if (e.kind === 'scav' ? !mapLayers.scav : !mapLayers.extracts) continue;
    const [x, y] = P(e.position.x, e.position.z);
    const isExit = route?.exit && route.exit.name === e.name;
    const open = extractOpen(e, zone);
    const side = open === true ? 'open' : open === false ? 'closed' : '';
    const size = isExit ? 1.6 : open === true ? 1.35 : open === false ? 0.85 : 1.1;
    parts.push(`<circle class="rd-ex ${e.kind} ${side} ${isExit ? 'chosen' : ''}" cx="${x}" cy="${y}" r="${r * size}" stroke-width="${u * 2}"/>`);
    parts.push(label(x, y, e.name, `exit ${side} ${isExit ? 'chosen' : ''}`.trim()));
  }
  if (mapLayers.transits) {
    for (const t of m.transits) {
      const [x, y] = P(t.position.x, t.position.z);
      parts.push(`<rect class="rd-transit" x="${x - r}" y="${y - r}" width="${r * 2}" height="${r * 2}"/>`);
      parts.push(label(x, y, t.target ? 'To ' + t.target : t.name, 'transit'));
    }
  }

  if (route && (route.stops.length || route.exit)) {
    const pts = [route.start, ...route.stops, route.exit ? { x: route.exit.position.x, z: route.exit.position.z } : null].filter(Boolean).map((p) => P(p.x, p.z));
    if (pts.length > 1) parts.push(`<polyline class="rd-route" points="${pts.map((p) => p.join(',')).join(' ')}" stroke-width="${u * 3}" stroke-dasharray="${u * 9} ${u * 6}"/>`);
    route.stops.forEach((s, i) => {
      const [x, y] = P(s.x, s.z);
      parts.push(`<circle class="rd-stop" data-o="${esc(s.objectiveId)}" data-t="${esc(s.taskId)}" data-s="${s.spot ?? 0}" cx="${x}" cy="${y}" r="${r * 1.7}" stroke-width="${u * 2}"></circle>`);
      parts.push(`<text class="rd-stopn" x="${x}" y="${y + font * 0.36}" font-size="${font}" text-anchor="middle">${i + 1}</text>`);
    });
    if (routeStart) {
      const [x, y] = P(routeStart.x, routeStart.z);
      parts.push(`<circle class="rd-start" cx="${x}" cy="${y}" r="${r * 1.2}" stroke-width="${u * 2}"/>`);
      parts.push(label(x, y, 'Start', 'quest'));
    }
  }

  // Where you spawned this raid (your first screenshot).
  const sp = spawnPoint();
  if (sp && sp.from === 'screenshot') {
    const [x, y] = P(sp.x, sp.z);
    parts.push(`<circle class="rd-myspawn" cx="${x}" cy="${y}" r="${r * 1.3}" stroke-width="${u * 2}"/>`);
    parts.push(label(x, y, zone ? `Spawn (${zone.zone})` : 'Spawn', 'spawn'));
  }

  const pos = state.position;
  if (pos && pos.mapId === m.id) {
    const [x, y] = P(pos.x, pos.z);
    const yaw = ((pos.yaw + (m.headingOffset || 0)) * Math.PI) / 180;
    const [fx, fy] = P(pos.x + Math.sin(yaw), pos.z + Math.cos(yaw));
    const ang = (Math.atan2(fy - y, fx - x) * 180) / Math.PI + 90;
    const a = r * 2.6;
    parts.push(`<circle class="rd-me-ring" cx="${x}" cy="${y}" r="${a * 1.6}" stroke-width="${u * 1.5}"/>`);
    parts.push(`<polygon class="rd-me" stroke-width="${u * 1.5}" transform="translate(${x} ${y}) rotate(${ang})" points="0,${-a} ${a * 0.62},${a * 0.72} 0,${a * 0.3} ${-a * 0.62},${a * 0.72}"/>`);
  }

  g.innerHTML = parts.join('');
  markFocus();
  drawNextStep(route);
}

// ---------- focus: hovering a quest card, a route step or a spot lights up its spots and dims the rest ----------

let lastRoute = null;   // the route drawn last, for the spot panel's "stop 3 of your route"
let railFocus = null;   // { t: quest id } or { o: objective id } from the rail
let poiHover = null;    // { o, t, x, y } spot under the pointer on the map

function markFocus() {
  const g = $('#overlay');
  if (!g) return;
  const f = poiHover ?? railFocus;
  g.classList.toggle('focus', !!f);
  for (const n of g.querySelectorAll('[data-t]')) {
    n.classList.toggle('hl', !!f && (f.o ? n.dataset.o === f.o : n.dataset.t === f.t));
  }
}

function drawNextStep(route) {
  const el = $('#nextStep');
  if (!el) return;
  const pos = state.position && state.position.mapId === mapData.id ? state.position : null;
  const next = route?.stops[0];
  const target = next ?? (route?.exit ? { x: route.exit.position.x, z: route.exit.position.z, exitName: route.exit.name } : null);
  if (!target || !RAIDING.includes(state.raid.phase) || state.raid.mapId !== mapData.id) { el.hidden = true; return; }
  const where = pos ? ` <span class="sub">${Math.round(dist(pos, target))} m, ${relativeTurn(pos, target)}</span>` : '';
  el.hidden = false;
  if (!el.firstElementChild) {
    el.innerHTML = '<div class="ns-text"></div><button type="button" class="ns-photo" title="Show the photos big" hidden></button>';
    el.querySelector('.ns-photo').addEventListener('click', (e) => {
      const b = e.currentTarget;
      spotPhotos(b.dataset.o, b.dataset.t, Number(b.dataset.s));
    });
  }
  el.firstElementChild.innerHTML = (next
    ? `<span class="k">Next</span> <b>${esc(next.text)}</b>${where}<div class="sub">${esc(next.task)}</div>`
    : `<span class="k">Extract</span> <b>${esc(target.exitName)}</b>${where}`) + sideNote(route);
  // The wiki's photo of this spot, swapped only when the next stop changes (this runs on every pan and zoom).
  const ph = el.querySelector('.ns-photo');
  const key = next ? `${next.objectiveId}:${next.spot ?? 0}` : '';
  if (ph.dataset.key === key) return;
  ph.dataset.key = key;
  ph.hidden = true;
  ph.innerHTML = '';
  if (!next) return;
  Object.assign(ph.dataset, { o: next.objectiveId, t: next.taskId, s: next.spot ?? 0 });
  getWiki(next.taskId, mapData.id).then((w) => {
    const img = photosFor(w, next.objectiveId, next.spot ?? 0)[0];
    if (!img || ph.dataset.key !== key) return;
    ph.innerHTML = `<img src="${esc(img.src)}" alt=""><span class="ns-cap">${esc(img.caption)}</span>`;
    ph.hidden = false;
  });
}

/** One line under the next step about your spawn side: which way you came in, or how to find out. */
function sideNote(route) {
  if ((mapSides?.zones.length ?? 0) < 2) return '';
  const zone = route?.zone;
  if (!zone) return `<div class="ns-side">Press ${shotKey()} once after you spawn to see which extracts you can use.</div>`;
  const open = pmcExtracts().filter((e) => extractOpen(e, zone) === true).length;
  return `<div class="ns-side">${zone.from === 'screenshot' ? 'Spawned' : 'Start'}: <b>${esc(zone.zone)}</b> side, ${plural(open, 'extract')} open to you${route.closedPick ? `. ${esc(route.closedPick.name)} isn't one of them` : ''}</div>`;
}

/** The wiki photos for one spot: its own, else the objective's. */
function photosFor(w, oid, spot = 0) {
  if (!w) return [];
  const idx = w.bySpot?.[`${oid}:${spot}`] ?? w.byObjective?.[oid] ?? [];
  return idx.map((i) => w.images[i]).filter(Boolean);
}

const findSpot = (oid, spot = 0) =>
  mapData?.objectives.find((x) => x.objectiveId === oid && (x.spot ?? 0) === spot) ?? mapData?.objectives.find((x) => x.objectiveId === oid);

// ---------- spot panel: hover a quest spot to see what to do there, with the wiki's photo of it ----------

let poiAt = null; // pointer position, in page pixels

const BRING = { plantItem: 'Bring and place', plantQuestItem: 'Place', mark: 'Bring', useItem: 'Use' };

function poiHtml(o, card, wiki) {
  const stops = lastRoute?.stops ?? [];
  const n = stops.findIndex((s) => s.objectiveId === o.objectiveId && (s.spot ?? 0) === (o.spot ?? 0));
  const alt = n < 0 ? stops.findIndex((s) => s.objectiveId === o.objectiveId) : -1;
  const pos = state.position && state.position.mapId === mapData.id ? state.position : null;
  const kicker = [
    n >= 0 ? `Stop ${n + 1} of ${stops.length}`
      : alt >= 0 ? `Another spot for stop ${alt + 1}`
      : selectedTasks().has(o.taskId) ? 'In your raid plan' : 'Not in your raid plan',
    pos ? `${Math.round(dist(pos, { x: o.position.x, z: o.position.z }))} m from you` : '',
  ].filter(Boolean).join(' · ');
  const co = card?.objectives.find((x) => x.id === o.objectiveId);
  const count = co?.count ?? o.count ?? 1;
  const done = Math.min(count, co?.done ?? o.done ?? 0);
  const items = co && BRING[co.type] ? co.items : [];
  const keys = (card?.keys ?? []).filter((k) => k.mapId === mapData.id).flatMap((k) => k.items);

  let photo;
  if (wiki === undefined) photo = '<p class="faint">Loading the wiki’s photo…</p>';
  else if (!wiki || !wiki.images.length) photo = '<p class="faint">The wiki has no photos for this quest.</p>';
  else {
    const picks = photosFor(wiki, o.objectiveId, o.spot ?? 0);
    photo = picks.length
      ? `<figure class="poi-photo"><img src="${esc(picks[0].src)}" alt=""><figcaption>${esc(picks[0].caption)}</figcaption></figure>
         ${picks.length > 1 ? `<div class="poi-thumbs">${picks.slice(1, 5).map((p) => `<img src="${esc(p.src)}" alt="${esc(p.caption)}" title="${esc(p.caption)}">`).join('')}</div>` : ''}`
      : `<p class="faint">No wiki photo is labelled for this spot. The quest’s photos:</p>
         <div class="poi-thumbs">${wiki.images.slice(0, 4).map((p) => `<img src="${esc(p.src)}" alt="${esc(p.caption)}">`).join('')}</div>`;
    photo += `<p class="poi-hint">Click the spot to see ${picks.length > 1 ? 'these photos' : 'the photos'} big</p>
      <p class="poi-credit">Photos and captions: Escape from Tarkov Wiki (Fandom), CC BY-SA</p>`;
  }

  return `
    <p class="poi-kicker">${esc(kicker)}</p>
    <p class="poi-task">${esc(o.task)} <span class="sub">${esc(o.trader)}</span>${o.percent > 0 ? `<span class="pct">${o.percent}%</span>` : ''}</p>
    ${card ? warnHtml(questWarnings(card, wiki ?? null).slice(0, 2)) : ''}
    <div class="poi-do ${done >= count ? 'done' : ''}">
      <span class="k">Do here</span>
      <b>${esc(o.text)}</b>${count > 1 || done ? ` <span class="sub">${done}/${count}</span>` : ''}${done >= count ? ' <span class="ok-text">done</span>' : ''}
    </div>
    ${items.length ? `<div class="poi-line"><span class="k">${BRING[co.type]}</span>${items.slice(0, 4).map((i) => `${tile(i.iconLink, i.bg, '', i.name)}<span>${esc(i.name)}</span>`).join('')}</div>` : ''}
    ${co?.questItem ? `<div class="poi-line"><span class="k">Pick up</span><span>${esc(co.questItem)}</span></div>` : ''}
    ${keys.length ? `<div class="poi-line"><span class="k">Keys</span>${keys.slice(0, 3).map((i) => `${tile(i.iconLink, i.bg, '', i.name)}<span>${esc(i.shortName || i.name)}</span>`).join('')}</div>` : ''}
    ${photo}`;
}

async function showPoi(oid, tid, spot = 0) {
  const el = $('#poi');
  const o = findSpot(oid, spot);
  if (!el || !o) return;
  const key = `${oid}:${spot}`;
  poiHover = { o: oid, t: tid, s: spot, key };
  markFocus();
  const wiki = getWiki(tid, mapData.id);
  const card = getCard(tid).catch(() => null);
  if (el.dataset.key !== key) { el.dataset.key = key; el.innerHTML = poiHtml(o, null, undefined); }
  el.hidden = false;
  placePoi();
  const [c, w] = await Promise.all([card, wiki]);
  if (poiHover?.key !== key) return;
  el.innerHTML = poiHtml(o, c, w);
  placePoi();
}

// ---------- lightbox: click a spot to see its wiki photos big ----------

let lightbox = null; // { key, title, sub, own, all, list, i, url } while open

async function spotPhotos(oid, tid, spot = 0) {
  const o = findSpot(oid, spot);
  if (!o) return;
  hidePoi();
  const key = `${oid}:${spot}`;
  openLightbox({ key, title: o.task, sub: o.text, own: null, all: [], list: [], i: 0, url: null });
  const w = await getWiki(tid, mapData.id);
  if (lightbox?.key !== key) return;
  const own = photosFor(w, oid, spot);
  Object.assign(lightbox, { own, all: w?.images ?? [], list: own.length ? own : w?.images ?? [], url: w?.url ?? null });
  drawLightbox();
}

function openLightbox(lb) {
  let el = $('#lightbox');
  if (!el) {
    el = document.createElement('div');
    el.id = 'lightbox';
    el.className = 'lb';
    el.setAttribute('role', 'dialog');
    el.setAttribute('aria-modal', 'true');
    el.setAttribute('aria-labelledby', 'lbTitle');
    el.hidden = true;
    document.body.append(el);
    el.addEventListener('click', (e) => {
      if (e.target === el || e.target.closest('.lb-x')) return closeLightbox();
      const nav = e.target.closest('[data-go]');
      if (nav) return stepLightbox(Number(nav.dataset.go));
      const th = e.target.closest('[data-i]');
      if (th) { lightbox.i = Number(th.dataset.i); return drawLightbox(); }
      if (e.target.closest('.lb-all')) {
        const showAll = lightbox.list !== lightbox.all;
        lightbox.list = showAll ? lightbox.all : lightbox.own;
        lightbox.i = 0;
        drawLightbox();
      }
    });
    document.addEventListener('keydown', (e) => {
      if (!lightbox) return;
      if (e.key === 'Escape') { e.preventDefault(); closeLightbox(); }
      else if (e.key === 'ArrowRight') { e.preventDefault(); stepLightbox(1); }
      else if (e.key === 'ArrowLeft') { e.preventDefault(); stepLightbox(-1); }
    });
  }
  lightbox = { ...lb, back: document.activeElement };
  el.hidden = false;
  drawLightbox();
  el.querySelector('.lb-x')?.focus();
}

function stepLightbox(d) {
  const n = lightbox?.list.length ?? 0;
  if (n < 2) return;
  lightbox.i = (lightbox.i + d + n) % n;
  drawLightbox();
}

function closeLightbox() {
  const el = $('#lightbox');
  if (el) { el.hidden = true; el.innerHTML = ''; }
  const back = lightbox?.back;
  lightbox = null;
  if (back?.isConnected) back.focus?.();
}

function drawLightbox() {
  const el = $('#lightbox');
  const lb = lightbox;
  if (!el || !lb) return;
  const pic = lb.list[lb.i];
  const many = lb.list.length > 1;
  const viewingAll = lb.list === lb.all && lb.own?.length;
  const body = lb.own === null
    ? '<p class="lb-empty">Loading the wiki’s photos…</p>'
    : !pic
      ? '<p class="lb-empty">The wiki has no photos for this quest.</p>'
      : `<figure class="lb-fig"><img src="${esc(pic.full ?? pic.src)}" alt="${esc(pic.caption || lb.title)}"><figcaption>${esc(pic.caption)}${pic.group ? ` <span class="faint">· ${esc(pic.group)}</span>` : ''}</figcaption></figure>`;
  const note = lb.own === null ? '' : !lb.own.length && lb.all.length ? 'No photo is labelled for this spot, so here are all of the quest’s.' : '';
  el.innerHTML = `
    <div class="lb-panel">
      <div class="lb-top">
        <div class="lb-head"><p class="lb-title" id="lbTitle">${esc(lb.title)}</p><p class="lb-sub">${esc(lb.sub)}</p></div>
        <button type="button" class="lb-x btn" aria-label="Close (Esc)">✕</button>
      </div>
      <div class="lb-stage">
        ${many ? '<button type="button" class="lb-nav prev" data-go="-1" aria-label="Previous photo">‹</button>' : ''}
        ${body}
        ${many ? '<button type="button" class="lb-nav next" data-go="1" aria-label="Next photo">›</button>' : ''}
      </div>
      ${many ? `<div class="lb-thumbs">${lb.list.map((p, i) => `<button type="button" data-i="${i}" class="${i === lb.i ? 'on' : ''}" aria-label="Photo ${i + 1}"><img src="${esc(p.src)}" alt=""></button>`).join('')}</div>` : ''}
      <div class="lb-foot">
        ${pic ? `<span class="lb-count">${lb.i + 1} / ${lb.list.length}${viewingAll ? ' (all of the quest’s photos)' : ''}</span>` : ''}
        ${note ? `<span class="sub">${note}</span>` : ''}
        ${lb.own?.length && lb.all.length > lb.own.length ? `<button type="button" class="btn small quiet lb-all">${viewingAll ? 'Only this spot’s photos' : `All ${lb.all.length} quest photos`}</button>` : ''}
        <span class="grow"></span>
        ${lb.url ? `<a class="sub" href="${esc(lb.url)}" target="_blank" rel="noopener noreferrer">Wiki page</a>` : ''}
        <span class="poi-credit">Escape from Tarkov Wiki (Fandom), CC BY-SA</span>
      </div>
    </div>`;
  el.querySelector('.lb-x').focus({ preventScroll: true });
}

function hidePoi() {
  if (!poiHover) return;
  poiHover = null;
  const el = $('#poi');
  if (el) el.hidden = true;
  markFocus();
}

// Beside the pointer, inside the map, flipped to the left near the right edge.
function placePoi() {
  const el = $('#poi'), wrap = $('#mapwrap');
  if (!el || el.hidden || !wrap || !poiAt) return;
  const r = wrap.getBoundingClientRect();
  const x = poiAt[0] - r.left, y = poiAt[1] - r.top, w = el.offsetWidth, h = el.offsetHeight, gap = 22;
  let left = x + gap;
  if (left + w > r.width - 8) left = x - gap - w;
  left = Math.max(8, Math.min(left, r.width - w - 8));
  const top = Math.max(8, Math.min(y - h * 0.3, r.height - h - 8));
  el.style.left = `${Math.round(left)}px`;
  el.style.top = `${Math.round(top)}px`;
}

// ---------- rail: quest cards you click in or out of the raid, then the route they make ----------

function qcardHtml(q, on) {
  const here = q.objectives.size;
  return `<button type="button" class="qcard ${on ? 'on' : ''}" data-task="${esc(q.id)}" data-status="${esc(q.status)}" data-card="${esc(q.id)}" aria-pressed="${on}">
    ${q.image ? `<img class="qc-img" src="${esc(q.image)}" alt="" loading="lazy">` : '<span class="qc-img"></span>'}
    <span class="qc-body">
      <span class="qc-name">${esc(q.name)}${q.percent > 0 ? `<span class="pct">${q.percent}%</span>` : ''}</span>
      <span class="qc-meta">${esc(q.trader)} · ${plural(here, 'objective')} here${q.status === 'active' ? '' : ' · not started'}</span>
    </span>
    <span class="qc-check" aria-hidden="true"></span>
  </button>`;
}

function setCard(c, yes) {
  setPicked(routePick(), c.dataset.task, c.dataset.status, yes);
  c.classList.toggle('on', yes);
  c.setAttribute('aria-pressed', yes);
}

/** After a tick or untick: only the map and the route change, so the cards stay exactly where they are. */
function planChanged() {
  saveRoute();
  drawOverlay();
  drawRoute();
  drawSetup();
}

function drawRail() {
  const rail = $('#rail');
  if (!rail || !mapData) return;
  const m = mapData;
  const raid = state.raid;
  const here = raid.mapId === m.id && RAIDING.includes(raid.phase);
  const pos = state.position && state.position.mapId === m.id ? state.position : null;
  const fix = pos
    ? `Your marker is from a screenshot ${ago(pos.at)}.`
    : `Press ${shotKey()} in raid to put yourself on the map.`;
  const quests = mapQuests();
  const chosen = selectedTasks();
  const from = pos ?? routeStart;
  const active = quests.filter((q) => q.status === 'active');
  const other = quests.filter((q) => q.status !== 'active');
  const cards = (list) => `<div class="qcards">${list.map((q) => qcardHtml(q, chosen.has(q.id))).join('')}</div>`;

  rail.innerHTML = `
    <section>
      <div class="mapname">${esc(m.name)}</div>
      ${here
        ? '<div class="clock" id="raidClock">--:--</div><div class="sub" id="raidClockNote"></div>'
        : `<p class="sub">Not in a raid here. Raids last ${m.raidMinutes} minutes.</p>`}
      <p class="note">${fix}</p>
    </section>
    <section>
      <h2 class="h">Quests for this raid<small id="planSummary"></small></h2>
      ${quests.length ? `
        <p class="note">Click a card to add it to the raid or drop it. Hover one to see the whole quest.</p>
        ${active.length ? `<p class="qgroup">Active</p>${cards(active)}` : ''}
        ${other.length ? `<p class="qgroup">Can start</p>${cards(other)}` : ''}
        <div class="route-tools"><button class="btn small quiet" type="button" data-all="1">Add all</button><button class="btn small quiet" type="button" data-all="0">Clear</button></div>`
        : '<p class="note">No quest has a marked spot on this map.</p>'}
    </section>
    <section id="railSetup" hidden></section>
    <section id="railRoute"></section>
    <section id="railExtracts">${extractsHtml(from, here)}</section>
    ${m.transits.length ? `<section><h2 class="h">Transits</h2>${m.transits.map((t) => `<div class="line"><span class="dot transit"></span><span class="grow">${esc(t.target ? 'To ' + t.target : t.name)}</span></div>`).join('')}</section>` : ''}
    ${m.bosses.length ? `<section><h2 class="h">Bosses</h2>${m.bosses.map((b) => `<div class="line"><span class="dot boss"></span><span class="grow">${esc(b.name)}</span><span class="sub">${Math.round(b.spawnChance * 100)}%</span></div>`).join('')}</section>` : ''}
  `;
  drawRoute();
  drawSetup();
  tick();
}

// ---------- take with you: one loadout list for every quest picked for this raid ----------

let setupKey = null;
let setupData = null; // a promise of the /api/setup answer for setupKey

async function drawSetup() {
  if (!$('#railSetup') || !mapData) return;
  const ids = [...selectedTasks()].sort();
  const key = `${mapData.id}|${ids.join(',')}`;
  if (key !== setupKey) {
    setupKey = key;
    setupData = ids.length
      ? api.get(`/api/setup?map=${encodeURIComponent(mapData.id)}&tasks=${ids.map(encodeURIComponent).join(',')}`).catch(() => null)
      : Promise.resolve(null);
  }
  const data = await setupData;
  // The rail may have been redrawn while this loaded: fill the box that's on the page now.
  const box = $('#railSetup');
  if (setupKey !== key || !box) return;
  const html = loadoutHtml(data);
  box.hidden = !html;
  box.innerHTML = html;
}

/** The extract list: the ones open from your spawn first, then the not-sure ones, then the ones you can't use. */
function extractsHtml(from, inRaidHere) {
  const zone = spawnZone();
  const zones = mapSides?.zones ?? [];
  const multi = zones.length > 1;
  const rank = (e, open) => (e.kind === 'scav' ? 3 : open === true ? 0 : open === null ? 1 : 2);
  const list = mapData.extracts.filter((e) => mapLayers.scav || e.kind !== 'scav')
    .map((e) => {
      const open = extractOpen(e, zone);
      return { e, open, rank: rank(e, open), d: from ? dist(from, { x: e.position.x, z: e.position.z }) : null };
    })
    .sort((a, b) => a.rank - b.rank || (a.d ?? 0) - (b.d ?? 0) || a.e.name.localeCompare(b.e.name));
  // Without a known side: which side each extract is for.
  const sideOf = (e) => {
    const zs = extractZones(e);
    if (!multi || e.kind === 'scav' || !zs) return '';
    return zs.length >= zones.length ? 'any spawn' : `${zs.join(', ')} side`;
  };
  const line = ({ e, open, d }) => {
    const tag = open === false ? 'not from your spawn' : zone && open === null && e.kind !== 'scav' ? 'not sure' : zone ? '' : sideOf(e);
    return `<div class="line ex ${open === true ? 'open' : open === false ? 'closed' : ''}">
      <span class="dot ${e.kind === 'pmc' ? 'pmc' : e.kind === 'scav' ? 'scav' : 'shared'}"></span>
      <span class="grow">${esc(e.name)}${e.kind === 'shared' ? ' <span class="faint">shared</span>' : ''}${tag ? ` <span class="ex-tag">${esc(tag)}</span>` : ''}</span>
      ${d != null ? `<span class="sub">${Math.round(d)} m</span>` : ''}</div>`;
  };
  const open = list.filter((x) => x.open === true).length;
  let head = '';
  if (zone) {
    const how = zone.from === 'screenshot' ? `from your screenshot${zone.mins != null ? ` ${zone.mins} min in` : ''}` : 'from the start you set';
    head = `<p class="side-head"><b>${esc(zone.zone)}</b> side <span class="sub">${how}</span></p>
      <p class="note">${plural(open, 'extract')} open to you, drawn big on the map. Grey ones are for the other side.</p>`;
  } else if (multi) {
    head = `<p class="note">The extracts you can use depend on where you spawn. ${inRaidHere ? `Press ${shotKey()} once right after you spawn` : 'Set a start on the map where you spawned'} to see yours.</p>`;
  }
  return `<h2 class="h">Extracts${zone ? `<small>${open} open</small>` : ''}</h2>
    ${head}
    ${list.map(line).join('') || '<p class="note">None listed.</p>'}
    ${multi ? `<p class="note faint">Spawn sides: ${esc(mapSides.source)}. They can lag the live patch.</p>` : ''}`;
}

function drawRoute() {
  const box = $('#railRoute');
  if (!box || !mapData) return;
  const quests = mapQuests();
  const chosen = selectedTasks();
  const route = planRoute();
  const pick = routePick();
  const pos = state.position && state.position.mapId === mapData.id ? state.position : null;
  const from = pos ?? routeStart;
  const legs = [];
  let prev = route.start;
  for (const s of route.stops) { legs.push(prev ? Math.round(dist(prev, s)) : null); prev = s; }

  const sum = $('#planSummary');
  if (sum) sum.textContent = quests.length ? `${chosen.size} of ${quests.length} picked` : '';
  box.innerHTML = `
    <h2 class="h">Route<small>${route.stops.length ? `${plural(route.stops.length, 'stop')}, about ${Math.round(route.length)} m` : 'pick quests above'}</small></h2>
    ${route.stops.length || route.exit ? `<ol class="steps">
      ${route.stops.map((s, i) => `<li data-stop="${esc(s.objectiveId)}" title="Show on the map"><span class="n">${i + 1}</span><span class="grow"><b>${esc(s.text)}</b><div class="sub"><span data-card="${esc(s.taskId)}">${esc(s.task)}</span>${legs[i] != null ? `, ${legs[i]} m` : ''}</div></span>
        <button class="btn small quiet" type="button" data-done="${esc(s.objectiveId)}" data-count="${s.count ?? 1}" title="Mark this objective done">Done</button></li>`).join('')}
      ${route.exit ? `<li class="exit"><span class="n">⇥</span><span class="grow"><b>${esc(route.exit.name)}</b><div class="sub">extract${pick.extract && !route.closedPick ? '' : route.zone ? ', nearest open one to the last stop' : ', nearest to the last stop'}</div></span></li>` : ''}
    </ol>` : ''}
    ${route.closedPick ? `<p class="warn-note">${esc(route.closedPick.name)} isn’t open from your spawn (${esc(route.zone.zone)} side), so the route ends at ${esc(route.exit?.name ?? 'another extract')}.</p>` : ''}
    <div class="route-tools">
      <label class="sub">Extract <select id="routeExit"><option value="">Nearest${route.zone ? ' open' : ''}</option>${pmcExtracts().map((e) => `<option value="${esc(e.name)}" ${pick.extract === e.name ? 'selected' : ''}>${esc(e.name)}${extractOpen(e, route.zone) === false ? ' (not from your spawn)' : ''}</option>`).join('')}</select></label>
      <button class="btn small" type="button" id="pickStart">${routeStart ? 'Move start' : 'Set start on map'}</button>
      ${routeStart ? '<button class="btn small quiet" type="button" id="clearStart">Clear start</button>' : ''}
    </div>
    <p class="note">${from ? '' : 'No start yet: the route starts at the first stop. Take a screenshot in raid or set a start. '}Lines are straight, not walking paths.</p>`;

  $('#routeExit').addEventListener('change', (e) => { routePick().extract = e.target.value; saveRoute(); drawOverlay(); drawRoute(); });
  $('#pickStart').addEventListener('click', () => { pickingStart = true; $('#mapwrap')?.classList.add('picking'); });
  $('#clearStart')?.addEventListener('click', () => { routeStart = null; drawMap(); });
  for (const b of $$('[data-done]', box)) {
    b.addEventListener('click', () => api.post(`/api/objectives/${b.dataset.done}`, { value: parseInt(b.dataset.count, 10) || 1 }));
  }
}

/** Centres the map on an objective's spot (the route's choice when it has several). */
function centreOnSpot(oid) {
  const s = lastRoute?.stops.find((x) => x.objectiveId === oid) ?? mapData.objectives.find((x) => x.objectiveId === oid)?.position;
  if (!s || !cam) return;
  const [x, y] = P(s.x, s.z);
  follow = false;
  syncFollow();
  cam = { ...cam, x: x - cam.w / 2, y: y - cam.h / 2 };
  applyCam();
  scheduleOverlay();
}

/** Clicks and hovers on the rail, wired once per page render (the rail's contents are redrawn often). */
function wireRail() {
  const rail = $('#rail');
  rail.addEventListener('click', (e) => {
    const card = e.target.closest('.qcard');
    if (card) { setCard(card, card.getAttribute('aria-pressed') !== 'true'); planChanged(); return; }
    const all = e.target.closest('[data-all]');
    if (all) { for (const c of $$('.qcard', rail)) setCard(c, all.dataset.all === '1'); planChanged(); return; }
    const stop = e.target.closest('[data-stop]');
    if (stop && !e.target.closest('button')) centreOnSpot(stop.dataset.stop);
  });
  rail.addEventListener('mouseover', (e) => {
    const c = e.target.closest('.qcard, [data-stop]');
    const f = !c ? null : c.dataset.stop ? { o: c.dataset.stop } : { t: c.dataset.task };
    if ((f?.o ?? f?.t) === (railFocus?.o ?? railFocus?.t)) return;
    railFocus = f;
    markFocus();
  });
  rail.addEventListener('mouseleave', () => { railFocus = null; markFocus(); });
}

// ---------- screenshot on an objective = done: a toast to undo it, or to say which one when it can't tell ----------

let spotSeen = sessionStorage.getItem('rd.spotSeen') ?? '';
let spotTimer = 0;

function spotToast() {
  const s = state.lastSpot;
  if (!s || s.at === spotSeen) return;
  spotSeen = s.at;
  sessionStorage.setItem('rd.spotSeen', s.at);
  if (Date.now() - new Date(s.at) > 120000) return; // old news (the page was reloaded)
  let el = $('#spotToast');
  if (!el) {
    el = document.createElement('div');
    el.id = 'spotToast';
    el.className = 'spot-toast';
    el.setAttribute('role', 'status');
    el.setAttribute('aria-live', 'polite');
    document.body.append(el);
  }
  const close = () => { el.hidden = true; clearTimeout(spotTimer); };
  const name = (h) => `<b>${esc(h.text)}</b> <span class="sub">${esc(h.task)}</span>`;
  clearTimeout(spotTimer);
  if (s.done.length) {
    el.innerHTML = `<span class="st-icon" aria-hidden="true">✓</span>
      <span class="st-text">Done from your screenshot: ${s.done.map(name).join('; ')}</span>
      <button type="button" class="btn small" data-undo>Undo</button>`;
    el.querySelector('[data-undo]').addEventListener('click', async () => {
      close();
      for (const h of s.done) await api.post(`/api/objectives/${h.objectiveId}`, { value: h.before, spot: h.spot, undo: true });
    });
    spotTimer = setTimeout(close, 15000);
  } else {
    el.innerHTML = `<span class="st-icon ask" aria-hidden="true">?</span>
      <span class="st-text">You're on ${plural(s.choices.length, 'objective')}. Which did you do?</span>
      <span class="st-choices">${s.choices.map((h, i) => `<button type="button" class="btn small" data-pick="${i}">${esc(h.text)} <span class="sub">${esc(h.task)}</span></button>`).join('')}
      <button type="button" class="btn small quiet" data-none>Neither</button></span>`;
    for (const b of el.querySelectorAll('[data-pick]')) {
      b.addEventListener('click', async () => {
        close();
        const h = s.choices[Number(b.dataset.pick)];
        await api.post(`/api/objectives/${h.objectiveId}`, { value: h.after, spot: h.spot });
      });
    }
    el.querySelector('[data-none]').addEventListener('click', close);
    spotTimer = setTimeout(close, 45000);
  }
  el.hidden = false;
}

/** A new screenshot position arrived. */
function onPosition() {
  if (view !== 'map' || !mapData) return;
  if (follow) centreOnYou(); else drawMap();
}

function tick() {
  updateRaidPill();
  const el = $('#raidClock');
  if (!el || !state || !mapData) return;
  const raid = state.raid;
  if (raid.phase === 'InRaid' && raid.startedAt) {
    const elapsed = Date.now() - new Date(raid.startedAt).getTime();
    const left = mapData.raidMinutes * 60000 - elapsed;
    el.innerHTML = `${clock(left)}<small>left</small>`;
    $('#raidClockNote').textContent = `${clock(elapsed)} in. Counted from when the raid loaded, so it's approximate.`;
  } else {
    el.textContent = raid.phase === 'Matching' ? 'Matching' : 'Loading';
    $('#raidClockNote').textContent = '';
  }
}
setInterval(tick, 1000);

'use strict';

// ---------- Map labels: the important names first, and nothing printed on top of something else ----------

const overlaps = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;

/**
 * Places labels so they don't cover each other. Each is { x, y, text, size, priority } in map units, plus:
 * cls, attrs (extra attributes), gap (distance from the point), centre (true: centred on the point, for area names),
 * rotate (degrees), must (print it even where it's crowded), apart (skip it within this distance of the same text).
 * taken: boxes nothing may cover, e.g. the numbered stops. Returns the SVG for the ones that fit.
 */
function placeLabels(list, taken = []) {
  const boxes = [...taken];
  const seen = [];
  const out = [];
  for (const l of [...list].sort((a, b) => b.priority - a.priority)) {
    if (l.apart && seen.some((s) => s.text === l.text && Math.hypot(s.x - l.x, s.y - l.y) < l.apart)) continue;
    const w = l.text.length * l.size * 0.55, h = l.size * 1.1, gap = l.gap ?? 0;
    // Where the text may start (left end, vertical middle): right of the point, then left, below, above.
    const spots = l.centre ? [[l.x - w / 2, l.y]]
      : [[l.x + gap, l.y], [l.x - gap - w, l.y], [l.x - w / 2, l.y + gap + h / 2], [l.x - w / 2, l.y - gap - h / 2]];
    const flat = (l.rotate ?? 0) % 180 === 0;
    const boxAt = ([x, y]) => (flat ? { x, y: y - h / 2, w, h }
      : { x: l.x - Math.max(h, w * Math.abs(Math.cos((l.rotate * Math.PI) / 180))) / 2, y: l.y - Math.max(h, w * Math.abs(Math.sin((l.rotate * Math.PI) / 180))) / 2,
        w: Math.max(h, w * Math.abs(Math.cos((l.rotate * Math.PI) / 180))), h: Math.max(h, w * Math.abs(Math.sin((l.rotate * Math.PI) / 180))) });
    const at = spots.find((s) => { const b = boxAt(s); return !boxes.some((o) => overlaps(b, o)); }) ?? (l.must ? spots[0] : null);
    if (!at) continue;
    boxes.push(boxAt(at));
    seen.push(l);
    const [tx, ty, anchor] = l.centre ? [l.x, l.y, 'middle'] : [at[0], at[1], 'start'];
    out.push(`<text class="${l.cls ?? ''}" ${l.attrs ?? ''} x="${tx}" y="${ty + l.size / 3}" font-size="${l.size}" stroke-width="${l.size / 4}" text-anchor="${anchor}"${l.rotate ? ` transform="rotate(${l.rotate} ${l.x} ${l.y})"` : ''}>${esc(l.text)}</text>`);
  }
  return out.join('');
}

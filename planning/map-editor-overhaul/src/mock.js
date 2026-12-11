// Shared pieces of the editor mockup pages: the icon set, the HUD shell every workspace shares (top bar,
// status bar, hint strip), and helpers that draw world-space overlays (selection outlines, gizmos, dimension
// tags) through the SAME camera the background picture was rendered with, so they land on the right pixels.
//
// A page marks up icons as <i data-ic="move"></i> and shell parts as <div data-top="fly"></div>; this file
// fills them in. Nothing here is game code: it exists only to produce the pictures in ../mockups/.
(function () {
  'use strict';

  // ------------------------------------------------------------------ icons (24x24, stroked)
  const I = {
    select: 'M5 3l14 8-6 2-2 6z',
    brush: 'M12 3l8 4.5v9L12 21l-8-4.5v-9zM12 12l8-4.5M12 12v9M12 12L4 7.5',
    face: 'M12 3l8 4.5v9L12 21l-8-4.5v-9zM12 12v9M4 7.5l8 4.5 8-4.5M6.5 11.5l3 1.7M6.5 14.5l3 1.7',
    edge: 'M6 18L18 6M6 18m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0M18 6m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0',
    vertex: 'M12 5L5 18h14zM12 5m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0M5 18m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0M19 18m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0',
    patch: 'M3 17c4-9 14-9 18 0M3 11c4-7 14-7 18 0M7 8.5v9.5M12 6v10M17 8.5v9.5',
    shader: 'M4 4h16v16H4zM4 12h16M12 4v16M4 4l8 8M12 12l8 8',
    entity: 'M12 21s-6-6.2-6-11a6 6 0 1 1 12 0c0 4.8-6 11-6 11zM12 10m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0',
    light: 'M9 18h6M10 21h4M12 3a6 6 0 0 0-4 10.5c.7.7 1 1.5 1 2.5h6c0-1 .3-1.8 1-2.5A6 6 0 0 0 12 3z',
    paint: 'M18 3l3 3-9 9-3-3zM9 12l3 3c-.5 3-3 5-8 5 1-1 2-2 2-4 0-2 1.500-3.500 3-4z',
    waypoint: 'M5 19m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0M19 5m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0M12 12m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0M6.500 17.500l4-4M13.500 10.500l4-4',
    clip: 'M4 7h16v11H4zM2 21L22 4',
    measure: 'M3 16L16 3l5 5L8 21zM7 14l2 2M10 11l2 2M13 8l2 2',
    build: 'M3 20h5v-5h5v-5h5V5h3',
    move: 'M12 3v18M3 12h18M12 3l-3 3M12 3l3 3M12 21l-3-3M12 21l3-3M3 12l3-3M3 12l3 3M21 12l-3-3M21 12l-3 3',
    rotate: 'M20 12a8 8 0 1 1-3-6.200M20 4v5h-5',
    scale: 'M4 14v6h6M20 10V4h-6M4 20L20 4',
    plus: 'M12 5v14M5 12h14',
    minus: 'M5 12h14',
    paste: 'M8 5h8v3H8zM6 6H5v15h14V6h-1M9 12h6M9 16h6',
    copy: 'M8 8h12v12H8zM4 16V4h12',
    trash: 'M4 7h16M9 7V4h6v3M6 7l1 14h10l1-14',
    eye: 'M2 12s4-7 10-7 10 7 10 7-4 7-10 7S2 12 2 12zM12 12m-3 0a3 3 0 1 0 6 0a3 3 0 1 0-6 0',
    hide: 'M2 12s4-7 10-7 10 7 10 7-4 7-10 7S2 12 2 12zM4 4l16 16',
    grid: 'M4 4h16v16H4zM4 9.300h16M4 14.700h16M9.300 4v16M14.700 4v16',
    magnet: 'M6 4v8a6 6 0 0 0 12 0V4h-4v8a2 2 0 0 1-4 0V4zM6 8h4M14 8h4',
    undo: 'M9 14L4 9l5-5M4 9h10a6 6 0 0 1 0 12h-3',
    redo: 'M15 14l5-5-5-5M20 9H10a6 6 0 0 0 0 12h3',
    save: 'M5 3h11l3 3v15H5zM8 3v6h7V3M8 21v-7h8v7',
    play: 'M7 4l13 8-13 8z',
    wand: 'M4 20L15 9M14 4v3M12.500 5.500h3M19 8v4M17 10h4M18 15v2M17 16h2',
    blocks: 'M4 4h7v7H4zM13 4h7v7h-7zM4 13h7v7H4zM13 13h7v7h-7z',
    fly: 'M3 7h12v10H3zM15 10l6-3v10l-6-3z',
    radiant: 'M3 4h18v16H3zM12 4v16M3 12h18',
    search: 'M11 11m-7 0a7 7 0 1 0 14 0a7 7 0 1 0-14 0M21 21l-4.500-4.500',
    gear: 'M12 12m-3 0a3 3 0 1 0 6 0a3 3 0 1 0-6 0M12 2v3M12 19v3M2 12h3M19 12h3M4.900 4.900l2.100 2.100M17 17l2.100 2.100M4.900 19.100L7 17M17 7l2.100-2.100',
    pin: 'M9 3h6l-1 6 4 4H6l4-4zM12 13v8',
    lock: 'M6 11h12v10H6zM8 11V7a4 4 0 0 1 8 0v4',
    dice: 'M4 4h16v16H4zM8.500 8.500v.010M15.500 8.500v.010M12 12v.010M8.500 15.500v.010M15.500 15.500v.010',
    layers: 'M12 3l9 5-9 5-9-5zM3 13l9 5 9-5M3 17l9 5 9-5',
    compare: 'M12 2v20M4 6h5v12H4zM15 6h5v12h-5z',
    stairs: 'M3 20h5v-5h5v-5h5V5h3',
    arch: 'M4 20V11a8 8 0 0 1 16 0v9M8 20v-9a4 4 0 0 1 8 0v9',
    cylinder: 'M5 6c0-1.700 3.100-3 7-3s7 1.300 7 3-3.100 3-7 3-7-1.300-7-3zM5 6v12c0 1.700 3.100 3 7 3s7-1.300 7-3V6',
    wedge: 'M3 19h18L3 7z',
    room: 'M3 3h18v18H3zM7 7h10v10H7z',
    door: 'M6 21V3h12v18M3 21h18M14 12v.010',
    array: 'M3 9h4v6H3zM10 9h4v6h-4zM17 9h4v6h-4z',
    check: 'M9 12l2 2 4-4M12 3l8 3v6c0 5-3.500 8-8 9-4.500-1-8-4-8-9V6z',
    replace: 'M4 7h13l-3-3M20 17H7l3 3',
    link: 'M10 14a4 4 0 0 0 5.700 0l3-3a4 4 0 0 0-5.700-5.700l-1 1M14 10a4 4 0 0 0-5.700 0l-3 3a4 4 0 0 0 5.700 5.700l1-1',
    sun: 'M12 12m-4 0a4 4 0 1 0 8 0a4 4 0 1 0-8 0M12 2v2M12 20v2M2 12h2M20 12h2M5 5l1.500 1.500M17.500 17.500L19 19M5 19l1.500-1.500M17.500 6.500L19 5',
    fill: 'M5 12l7-7 7 7-7 7zM12 5V2M20 16.500c0 1.400-1 2.500-1 2.500s-1-1.100-1-2.500 1-2.500 1-2.500 1 1.100 1 2.500z',
    pick: 'M14 5l5 5M16 3l5 5-3 3-5-5zM13 8l-9 9v3h3l9-9',
    axe: 'M4 9c4-5 12-5 16 0M12 6v15',
    help: 'M12 12m-9 0a9 9 0 1 0 18 0a9 9 0 1 0-18 0M9.500 9.500a2.500 2.500 0 1 1 3.500 2.300c-.7.3-1 .9-1 1.700M12 17v.010',
    chev: 'M9 6l6 6-6 6',
    down: 'M6 9l6 6 6-6',
    x: 'M6 6l12 12M18 6L6 18',
    ok: 'M5 12l5 5 9-10',
    flag: 'M5 21V4M5 4h12l-2 4 2 4H5',
    person: 'M12 7m-3 0a3 3 0 1 0 6 0a3 3 0 1 0-6 0M6 21v-3a6 6 0 0 1 12 0v3',
    cloud: 'M7 18h10a4 4 0 0 0 .5-8A6 6 0 0 0 6 9.500 4.300 4.300 0 0 0 7 18z',
    warn: 'M12 3l10 18H2zM12 10v5M12 18v.010',
    info: 'M12 12m-9 0a9 9 0 1 0 18 0a9 9 0 1 0-18 0M12 11v6M12 7.500v.010',
    hollow: 'M4 4h16v16H4zM8 8h8v8H8z',
    merge: 'M4 4h9v9H4zM11 11h9v9h-9z',
    flip: 'M12 3v18M9 7L4 12l5 5zM15 7l5 5-5 5z',
    focus: 'M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5M12 12m-2 0a2 2 0 1 0 4 0a2 2 0 1 0-4 0',
    drop: 'M12 3v12M7 11l5 5 5-5M4 21h16',
    group: 'M3 3h6v6H3zM15 15h6v6h-6zM9 6h9v9M6 9v9h9',
    menu: 'M4 6h16M4 12h16M4 18h16',
    pad: 'M4 19h16M7 19l2-4h6l2 4M12 12V4M9 7l3-3 3 3',
    item: 'M12 3l8 5v8l-8 5-8-5V8z',
    target: 'M12 12m-8 0a8 8 0 1 0 16 0a8 8 0 1 0-16 0M12 12m-3 0a3 3 0 1 0 6 0a3 3 0 1 0-6 0M12 2v4M12 18v4M2 12h4M18 12h4',
    speed: 'M4 18a9 9 0 1 1 16 0M12 13l4-5',
    clock: 'M12 12m-9 0a9 9 0 1 0 18 0a9 9 0 1 0-18 0M12 7v5l3 2',
    list: 'M8 6h12M8 12h12M8 18h12M4 6v.010M4 12v.010M4 18v.010',
    image: 'M3 5h18v14H3zM3 16l5-5 4 4 3-3 6 6M15.500 9.500v.010',
    bolt: 'M13 2L5 14h6l-1 8 8-12h-6z',
  };
  const ic = (n, cls) => `<svg class="ic ${cls || ''}" viewBox="0 0 24 24"><path d="${I[n] || I.info}"/></svg>`;
  const kbd = (k, cls) => `<span class="kbd ${cls || ''}">${k}</span>`;
  const mouse = (b) => `<i class="mouse ${b}"></i>`;

  // ------------------------------------------------------------------ shell
  const WS = [['blocks', 'Blocks', 'F5'], ['fly', 'Fly', 'F6'], ['radiant', 'Radiant', 'F7'], ['wand', 'Decorate', 'F8'], ['play', 'Play', 'F9']];
  function topbar(active, o) {
    o = o || {};
    const tabs = WS.map(([i, n, k]) => `<div class="${n.toLowerCase() === active ? 'on' : ''}">${ic(i)}${n}${kbd(k, 'sm')}</div>`).join('');
    return `<div class="topbar">
      <div class="ws">${tabs}</div>
      <div class="mapname"><span class="dot"></span><b>${o.map || 'atrium_wip'}</b><span class="dim">.vmap · ${o.dirty || '3 unsaved changes'}</span></div>
      <div class="grow"></div>
      ${o.extra || ''}
      <div class="chip">${ic('check', 'sm')}<span>${o.problems || 'No problems'}</span></div>
      <div class="avatars"><i style="background:#f0731c">Br</i><i style="background:#6db4f2">Mi</i></div>
      <div class="btn sm ghost">${ic('search', 'sm')}Find a command ${kbd('F1', 'sm')}</div>
      <div class="btn sm ghost">${ic('gear', 'sm')}Editor settings</div>
    </div>`;
  }
  function status(items, right) {
    const one = ([icon, label, val, key, on]) => `<div class="item ${on ? 'on' : ''}">${icon ? ic(icon, 'sm') : ''}${label ? label + ' ' : ''}<b>${val}</b>${key ? kbd(key, 'sm') : ''}</div>`;
    return `<div class="status">${items.map(one).join('')}<div class="grow"></div>${(right || []).map(one).join('')}</div>`;
  }
  const hints = (list) => `<div class="hints">${list.map(([g, t]) => `<span>${g}<b>${t}</b></span>`).join('')}</div>`;

  // ------------------------------------------------------------------ world overlay
  function world(shot, w, h, draw, ox, oy) {
    const cam = VX.camera(Object.assign({ w: w || 1600, h: h || 900 }, shot));
    const near = (pts) => {          // clip a polygon to the front of the camera before projecting
      const out = [], d = (p) => VX.dot(VX.sub(p, cam.pos), cam.f) - 4;
      for (let i = 0; i < pts.length; i++) {
        const a = pts[i], b = pts[(i + 1) % pts.length], da = d(a), db = d(b);
        if (da >= 0) out.push(a);
        if ((da < 0) !== (db < 0)) out.push(VX.add(a, VX.mul(VX.sub(b, a), da / (da - db))));
      }
      return out;
    };
    const pt = (p) => { const q = cam.project(p); return q ? [q[0], q[1]] : null; };
    const str = (pts) => pts.map((p) => { const q = cam.project(p); return q[0].toFixed(1) + ',' + q[1].toFixed(1); }).join(' ');
    const W = {
      cam, pt,
      poly(pts, cls, attr) { const c = near(pts); return c.length < 3 ? '' : `<polygon class="${cls}" points="${str(c)}" ${attr || ''}/>`; },
      line(a, b, cls, attr) { const c = near([a, b]); if (c.length < 2) return ''; const p = pt(c[0]), q = pt(c[1]); return `<line class="${cls}" x1="${p[0].toFixed(1)}" y1="${p[1].toFixed(1)}" x2="${q[0].toFixed(1)}" y2="${q[1].toFixed(1)}" ${attr || ''}/>`; },
      // The faces of a brush that look at the camera, as outlined polygons: the classic selection wireframe.
      brush(b, cls) {
        return VX.windings(b).filter((f) => VX.dot(f.n, cam.pos) - b.planes[f.plane].d > 0).map((f) => W.poly(f.pts, cls)).join('');
      },
      boxOf(min, max, cls) { return W.brush(VX.box(min, max), cls); },
      tag(p, text, o) {
        o = o || {};
        const q = Array.isArray(p) && p.length === 3 ? pt(p) : p; if (!q) return '';
        const wdt = text.length * 7.4 + 14, x = q[0] + (o.dx || 0), y = q[1] + (o.dy || 0);
        return `<rect class="dimtag" style="${o.fill ? 'fill:' + o.fill : ''}" x="${(x - wdt / 2).toFixed(1)}" y="${(y - 10).toFixed(1)}" width="${wdt.toFixed(1)}" height="20" rx="3"/>` +
          `<text class="dimtext" style="${o.color ? 'fill:' + o.color : ''}" x="${x.toFixed(1)}" y="${(y + 4.5).toFixed(1)}" text-anchor="middle">${text}</text>`;
      },
      label(p, text, o) {
        o = o || {};
        const q = Array.isArray(p) && p.length === 3 ? pt(p) : p; if (!q) return '';
        return `<text class="lbl" style="${o.style || ''}" x="${(q[0] + (o.dx || 0)).toFixed(1)}" y="${(q[1] + (o.dy || 0)).toFixed(1)}" text-anchor="${o.anchor || 'middle'}">${text}</text>`;
      },
      dot(p, r, fill, stroke) { const q = pt(p); return q ? `<circle cx="${q[0].toFixed(1)}" cy="${q[1].toFixed(1)}" r="${r}" fill="${fill}" stroke="${stroke || 'none'}" stroke-width="1.5"/>` : ''; },
      // Three axis arrows with a cone-ish head and the two-axis plane pads, at a world point.
      gizmo(c, L, o) {
        o = o || {};
        const ax = [[1, 0, 0, 'axx'], [0, 1, 0, 'axy'], [0, 0, 1, 'axz']];
        let s = '';
        const pads = [[0, 1], [0, 2], [1, 2]];
        for (const [i, j] of pads) {
          const a = [0, 0, 0], b = [0, 0, 0]; a[i] = L * 0.28; b[j] = L * 0.28;
          const p0 = VX.add(c, VX.mul(VX.add(a, b), 0.45)), col = ['#ff5a5a', '#7ddc5a', '#5aa0ff'][3 - i - j];
          s += W.poly([p0, VX.add(p0, a), VX.add(VX.add(p0, a), b), VX.add(p0, b)], '', `fill="${col}" fill-opacity=".28" stroke="${col}" stroke-width="1.2"`);
        }
        for (const [x, y, z, cls] of ax) {
          const d = [x, y, z], tip = VX.add(c, VX.mul(d, L)), p = pt(c), q = pt(tip); if (!p || !q) continue;
          const hot = o.hot === cls;
          s += `<line class="ax ${cls}" x1="${p[0]}" y1="${p[1]}" x2="${q[0]}" y2="${q[1]}" style="${hot ? 'stroke-width:6;stroke:#ffd23a' : ''}"/>`;
          const dx = q[0] - p[0], dy = q[1] - p[1], l = Math.hypot(dx, dy) || 1, ux = dx / l, uy = dy / l;
          const bx = q[0] - ux * 2, by = q[1] - uy * 2;
          s += `<polygon class="${cls}" style="${hot ? 'fill:#ffd23a;stroke:#ffd23a' : ''}" stroke-width="1" points="${q[0] + ux * 14},${q[1] + uy * 14} ${bx - uy * 6.5},${by + ux * 6.5} ${bx + uy * 6.5},${by - ux * 6.5}"/>`;
        }
        const p = pt(c);
        s += `<rect x="${p[0] - 5}" y="${p[1] - 5}" width="10" height="10" fill="#fff" stroke="#0a0f18" stroke-width="1.5"/>`;
        return s;
      },
      // A dimension line between two world points with a size tag in the middle and small end ticks.
      dim(a, b, text, o) {
        const p = pt(a), q = pt(b); if (!p || !q) return '';
        const dx = q[0] - p[0], dy = q[1] - p[1], l = Math.hypot(dx, dy) || 1, nx = -dy / l * 5, ny = dx / l * 5;
        return `<path class="dimline" d="M${p[0]},${p[1]}L${q[0]},${q[1]}M${p[0] - nx},${p[1] - ny}L${p[0] + nx},${p[1] + ny}M${q[0] - nx},${q[1] - ny}L${q[0] + nx},${q[1] + ny}"/>` +
          W.tag([(p[0] + q[0]) / 2, (p[1] + q[1]) / 2], text, o);
      },
    };
    const inner = draw(W).join ? draw(W).join('') : draw(W);
    return `<svg class="world" viewBox="0 0 ${cam.w} ${cam.h}" style="${ox !== undefined ? `left:${ox}px;top:${oy}px;right:auto;bottom:auto;` : ''}width:${cam.w}px;height:${cam.h}px">${inner}</svg>`;
  }

  /** The first brush a ray hits: used to work out what the crosshair is over. */
  function pick(brushes, o, d, skip) {
    let best = null, bt = 1e9, bn = null;
    for (const b of brushes) {
      if (skip && skip(b)) continue;
      let t0 = 0, t1 = 1e9, n0 = null, ok = true;
      for (const pl of b.planes) {
        const dn = VX.dot(pl.n, d), dist = VX.dot(pl.n, o) - pl.d;
        if (Math.abs(dn) < 1e-9) { if (dist > 0) { ok = false; break; } continue; }
        const t = -dist / dn;
        if (dn < 0) { if (t > t0) { t0 = t; n0 = pl.n; } } else if (t < t1) t1 = t;
        if (t0 > t1) { ok = false; break; }
      }
      if (ok && n0 && t0 < bt) { bt = t0; best = b; bn = n0; }
    }
    return best ? { brush: best, t: bt, n: bn, point: VX.add(o, VX.mul(d, bt)) } : null;
  }

  /** The first block a ray hits in a sparse cell map, with the face it entered through. */
  function pickCell(yard, o, d, max) {
    const S = yard.size, cell = o.map((v) => Math.floor(v / S)), step = d.map((v) => (v > 0 ? 1 : -1));
    const tMax = [0, 1, 2].map((k) => { const edge = (cell[k] + (d[k] > 0 ? 1 : 0)) * S; return d[k] === 0 ? 1e9 : (edge - o[k]) / d[k]; });
    const tDel = d.map((v) => (v === 0 ? 1e9 : Math.abs(S / v)));
    let n = [0, 0, 0], t = 0;
    for (let i = 0; i < 400 && t < (max || 2000); i++) {
      const m = yard.cells.get(cell.join(','));
      if (m) return { cell: cell.slice(), n, mat: m, t };
      if (cell[2] < 0) return { cell: cell.slice(), n: [0, 0, 1], mat: 'ground', t, ground: true };
      const k = tMax[0] < tMax[1] ? (tMax[0] < tMax[2] ? 0 : 2) : (tMax[1] < tMax[2] ? 1 : 2);
      t = tMax[k]; tMax[k] += tDel[k]; cell[k] += step[k]; n = [0, 0, 0]; n[k] = -step[k];
    }
    return null;
  }

  // An isometric cube drawn as an inline SVG: the hotbar and palette icon for a block material.
  const MATS = {
    brick: ['#b8553f', '#8c3d2c', '#6e2f22'], concrete: ['#b9bcc0', '#8f9398', '#70747a'], stone: ['#8e9285', '#6c7066', '#53574e'],
    wood: ['#c79a55', '#9a733a', '#77582b'], metal: ['#93a3b3', '#6a7a8a', '#4f5d6b'], glass: ['#bfe9f5', '#86c9dc', '#5faabf'],
    lamp: ['#fff3c0', '#ffd874', '#f0b93c'], grass: ['#7fb55a', '#8a6a44', '#6c5235'], sand: ['#e2cf9a', '#c2ac74', '#a08b58'],
    tile: ['#e9edf2', '#bcc4cf', '#98a2ae'], dark: ['#4c4f58', '#34363d', '#25272c'], hazard: ['#f2c230', '#c1961d', '#8f6f12'],
    red: ['#e2564e', '#b23c36', '#8a2c28'], blue: ['#4e8fe2', '#3669b2', '#284f8a'],
  };
  function cube(mat, size, shape) {
    const [t, l, r] = MATS[mat] || MATS.concrete, s = size || 40;
    let body;
    if (shape === 'slab') body = `<polygon points="20,14 36,22 20,30 4,22" fill="${t}"/><polygon points="4,22 20,30 20,38 4,30" fill="${l}"/><polygon points="36,22 20,30 20,38 36,30" fill="${r}"/>`;
    else if (shape === 'wedge') body = `<polygon points="4,30 20,22 36,30 20,38" fill="${r}" opacity=".0"/><polygon points="20,4 36,30 20,38 4,30" fill="${t}"/><polygon points="20,4 36,12 36,30" fill="${r}"/><polygon points="4,30 20,38 20,38" fill="${l}"/>`;
    else if (shape === 'stairs') body = `<polygon points="20,4 36,12 28,16 12,8" fill="${t}"/><polygon points="12,8 28,16 28,26 12,18" fill="${l}"/><polygon points="12,18 28,26 20,30 4,22" fill="${t}"/><polygon points="4,22 20,30 20,38 4,30" fill="${l}"/><polygon points="36,12 36,30 20,38 20,30 28,26 28,16" fill="${r}"/>`;
    else if (shape === 'pillar') body = `<polygon points="20,4 28,8 20,12 12,8" fill="${t}"/><polygon points="12,8 20,12 20,38 12,34" fill="${l}"/><polygon points="28,8 20,12 20,38 28,34" fill="${r}"/>`;
    else if (shape === 'arch') body = `<polygon points="20,4 36,12 20,20 4,12" fill="${t}"/><path d="M4,12L20,20V38L16,36V30a6,6 0 0 0 -8,-4V32L4,30Z" fill="${l}"/><path d="M36,12L20,20V38L24,36V30a6,6 0 0 1 8,-4V32L36,30Z" fill="${r}"/>`;
    else body = `<polygon points="20,4 36,12 20,20 4,12" fill="${t}"/><polygon points="4,12 20,20 20,38 4,30" fill="${l}"/><polygon points="36,12 20,20 20,38 36,30" fill="${r}"/>`;
    return `<svg viewBox="0 0 40 42" width="${s}" height="${s * 1.05}" style="display:block">${body}</svg>`;
  }

  function fillIn() {
    document.querySelectorAll('[data-ic]').forEach((e) => { e.outerHTML = ic(e.dataset.ic, e.className); });
    document.querySelectorAll('[data-top]').forEach((e) => { e.outerHTML = topbar(e.dataset.top, { map: e.dataset.map, dirty: e.dataset.dirty, problems: e.dataset.problems }); });
    document.querySelectorAll('[data-cube]').forEach((e) => { e.innerHTML = cube(e.dataset.cube, +e.dataset.size || 40, e.dataset.shape) + e.innerHTML; });
  }

  window.MOCK = { ic, kbd, mouse, topbar, status, hints, world, pick, pickCell, cube, fillIn, MATS };
})();

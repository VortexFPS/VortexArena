// Mockup theme packs: a miniature of the decoration system the plan specifies.
//
// Each theme is the three things a real theme pack carries, scaled down to what a ray-caster can draw:
//   * mat()  — the material palette by ROLE (wall, floor, trim, beam…), with the layered blends (moss,
//              grime, patina, lava veins) driven by the same inputs the plan names: height above the local
//              floor, ambient occlusion, and world-space noise. No UVs anywhere — projection is by world
//              position and dominant normal, exactly the "box projection by surface class" rule.
//   * kit()  — geometry added from the INTERPRETED map (vx-scene.js `sem`: wall runs, pillars, doors,
//              windows), never from the raw brush list. Every piece is tagged `kit` and stays within the
//              relief-depth rule: nothing here narrows a doorway or stands on a walkable floor.
//   * rig    — the lights, sun, fog and sky that go with it.
// Variants are parameter sets over one theme; the seed moves the jittered choices inside a variant.
(function (root) {
'use strict';
const VX = (typeof module !== 'undefined' && module.exports) ? require('./vx-scene.js') : root.VX;
const { box, clip, prism, spike, norm } = VX;

// ---------------------------------------------------------------------- noise
function hash3(x, y, z) {
  let h = Math.imul(x | 0, 374761393) ^ Math.imul(y | 0, 668265263) ^ Math.imul(z | 0, 1274126177);
  h = Math.imul(h ^ (h >>> 13), 1274126177);
  return ((h ^ (h >>> 16)) >>> 0) / 4294967296;
}
const sm = (t) => t * t * (3 - 2 * t);
const lerp = (a, b, t) => a + (b - a) * t;
const clamp01 = (x) => x < 0 ? 0 : x > 1 ? 1 : x;
const sstep = (a, b, x) => sm(clamp01((x - a) / (b - a)));
function vnoise(x, y, z) {
  const xi = Math.floor(x), yi = Math.floor(y), zi = Math.floor(z);
  const fx = sm(x - xi), fy = sm(y - yi), fz = sm(z - zi);
  const c = (i, j, k) => hash3(xi + i, yi + j, zi + k);
  return lerp(lerp(lerp(c(0, 0, 0), c(1, 0, 0), fx), lerp(c(0, 1, 0), c(1, 1, 0), fx), fy),
              lerp(lerp(c(0, 0, 1), c(1, 0, 1), fx), lerp(c(0, 1, 1), c(1, 1, 1), fx), fy), fz);
}
function fbm(p, s, oct) {
  let a = 0.5, f = s, v = 0;
  for (let i = 0; i < (oct || 4); i++) { v += a * vnoise(p[0] * f, p[1] * f, p[2] * f); a *= 0.5; f *= 2.03; }
  return v;
}
const mix3 = (a, b, t) => [lerp(a[0], b[0], t), lerp(a[1], b[1], t), lerp(a[2], b[2], t)];
const scale3 = (a, s) => [a[0] * s, a[1] * s, a[2] * s];

// ---------------------------------------------------------------------- patterns
function bricks(u, v, bw, bh, bond) {
  const row = Math.floor(v / bh), uu = u + ((row & 1) && bond ? bw / 2 : 0), col = Math.floor(uu / bw);
  const fu = uu - col * bw, fv = v - row * bh;
  return { id: hash3(col, row, 11), edge: Math.min(fu, bw - fu, fv, bh - fv), fu, fv, col, row };
}
function glyph(u, v, cw, ch, seed) {
  const col = Math.floor(u / cw), row = Math.floor(v / ch);
  const fx = (u - col * cw) / cw, fy = (v - row * ch) / ch;
  if (fx < 0.18 || fx > 0.82 || fy < 0.12 || fy > 0.88) return 0;
  const gx = Math.floor((fx - 0.18) / 0.64 * 3), gy = Math.floor((fy - 0.12) / 0.76 * 5);
  return hash3(col * 7 + gx, row * 13 + gy, seed) > 0.45 ? 1 : 0;
}
function segDist(px, py, ax, ay, bx, by) {
  const vx = bx - ax, vy = by - ay, wx = px - ax, wy = py - ay;
  const t = clamp01((wx * vx + wy * vy) / (vx * vx + vy * vy));
  return Math.hypot(wx - vx * t, wy - vy * t);
}
function pentagram(x, y, cx, cy, R) {
  const d = Math.hypot(x - cx, y - cy);
  if (d > R + 16) return 0;
  let m = Math.min(Math.abs(d - R), Math.abs(d - R - 10));
  for (let i = 0; i < 5; i++) {
    const a = Math.PI / 2 + i * 2 * Math.PI / 5, b = Math.PI / 2 + ((i + 2) % 5) * 2 * Math.PI / 5;
    m = Math.min(m, segDist(x, y, cx + R * Math.cos(a), cy + R * Math.sin(a), cx + R * Math.cos(b), cy + R * Math.sin(b)));
  }
  return 1 - sstep(1.5, 4.5, m);
}

// ---------------------------------------------------------------------- shared material pieces
const EM0 = [0, 0, 0];
function gameplay(h) {
  // Gameplay furniture keeps one look in every theme: the legibility rule, in miniature.
  if (h.role === 'pad') {
    const d = Math.hypot(h.p[0] - 360, h.p[1] - 120);
    const ring = (d > 22 && d < 30) || d < 8 ? 1 : 0;
    return { alb: [0.12, 0.14, 0.17], emi: scale3([0.25, 0.9, 1.0], ring * 4) };
  }
  if (h.role === 'pedestal') return { alb: [0.2, 0.22, 0.25], emi: [0.5, 0.12, 0.1] };
  if (h.role === 'item') return { alb: [0.9, 0.2, 0.25], emi: [3.2, 0.5, 0.6] };
  return null;
}

// ---------------------------------------------------------------------- kit helpers
function run(w) { const dx = w.b[0] - w.a[0], dy = w.b[1] - w.a[1], L = Math.hypot(dx, dy); return { dir: [dx / L, dy / L], L }; }
/** A box lying against a wall run: from s0 to s1 along it, standing `off` clear and `depth` proud of it. */
function wallBox(w, s0, s1, depth, z0, z1, props, off) {
  const r = run(w), o = off || 0;
  const p0 = [w.a[0] + r.dir[0] * s0 + w.n[0] * o, w.a[1] + r.dir[1] * s0 + w.n[1] * o];
  const p1 = [w.a[0] + r.dir[0] * s1 + w.n[0] * (o + depth), w.a[1] + r.dir[1] * s1 + w.n[1] * (o + depth)];
  return box([Math.min(p0[0], p1[0]), Math.min(p0[1], p1[1]), z0], [Math.max(p0[0], p1[0]), Math.max(p0[1], p1[1]), z1],
    Object.assign({ kit: true, space: w.space }, props));
}
function wallPoint(w, s, out, z) { const r = run(w); return [w.a[0] + r.dir[0] * s + w.n[0] * out, w.a[1] + r.dir[1] * s + w.n[1] * out, z]; }
function pbox(p, half, z0, z1, props) {
  return box([p.c[0] - half, p.c[1] - half, z0], [p.c[0] + half, p.c[1] + half, z1], Object.assign({ kit: true, space: 'hall' }, props));
}
/** Frame pieces on the room-side face of a doorway. Never inside the opening: a frame must not narrow it. */
function doorFrame(d, jw, proud, lh, props, out) {
  const face = (s, zc) => [d.c[0] + d.along[0] * s + d.n[0] * proud / 2, d.c[1] + d.along[1] * s + d.n[1] * proud / 2, zc];
  const mk = (s0, s1, z0, z1, pr) => {
    const a = face(s0, 0), b = face(s1, 0), h = proud / 2;
    const ex = Math.abs(d.n[0]) * h, ey = Math.abs(d.n[1]) * h;
    return box([Math.min(a[0], b[0]) - ex, Math.min(a[1], b[1]) - ey, z0], [Math.max(a[0], b[0]) + ex, Math.max(a[1], b[1]) + ey, z1],
      Object.assign({ kit: true, space: d.from }, pr || props));
  };
  out.push(mk(-d.w / 2 - jw, -d.w / 2, 0, d.h + lh));
  out.push(mk(d.w / 2, d.w / 2 + jw, 0, d.h + lh));
  out.push(mk(-d.w / 2, d.w / 2, d.h, d.h + lh));
  return mk;
}
function sconce(out, lights, pos, n, bracket, flame, color, radius, power) {
  const ex = Math.abs(n[0]) > 0.5 ? [6, 3] : [3, 6];
  out.push(box([pos[0] - ex[0], pos[1] - ex[1], pos[2] - 16], [pos[0] + ex[0], pos[1] + ex[1], pos[2]], { kit: true, role: bracket }));
  out.push(prism([pos[0] + n[0] * 3, pos[1] + n[1] * 3, pos[2] + 9], 5, 9, 6, 'z', { kit: true, role: flame, noShadow: true }));
  lights.push({ pos: [pos[0] + n[0] * 14, pos[1] + n[1] * 14, pos[2] + 14], color, radius, power });
}
const rng = (seed) => { let i = 0; return () => hash3(seed, ++i, 91); };

// ====================================================================== GREYBOX (the editor's own look)
const dev = {
  id: 'dev', label: 'Greybox',
  env: { ambient: [0.36, 0.38, 0.42], sky: () => [0.06, 0.075, 0.1], fog: null, sun: null, lightScale: 1 },
  mat(h) {
    const g = gameplay(h); if (g) return g;
    const line = (s, w) => { const a = Math.abs(((h.u / s) % 1 + 1) % 1 - 0.5), b = Math.abs(((h.v / s) % 1 + 1) % 1 - 0.5); return Math.max(a, b) > 0.5 - w / s ? 1 : 0; };
    let c;
    if (h.role === 'pillar') c = [0.52, 0.55, 0.60];
    else if (h.role === 'step') c = [0.30, 0.52, 0.66];
    else if (h.role === 'glass') return { alb: [0.3, 0.5, 0.6], emi: [0.25, 0.4, 0.5] };
    else if (h.role === 'crate') c = [0.55, 0.42, 0.26];
    else if (h.cls === 'floor') c = ((Math.floor(h.u / 64) + Math.floor(h.v / 64)) & 1) ? [0.40, 0.42, 0.45] : [0.46, 0.48, 0.51];
    else if (h.cls === 'slope') c = [0.34, 0.60, 0.55];
    else if (h.cls === 'ceil') c = [0.30, 0.31, 0.34];
    else c = [0.60, 0.60, 0.61];
    const k = 1 - 0.28 * line(64, 1.2) - 0.08 * line(16, 0.8);
    return { alb: scale3(c, k), emi: EM0 };
  },
  kit() { return { brushes: [], lights: null }; },
};

// ====================================================================== TECH BASE
const techVariants = {
  installation: { label: 'Installation', glow: [0.22, 0.85, 1.0], accent: [0.10, 0.46, 0.66], metal: [0.235, 0.265, 0.305], light: [0.78, 0.92, 1.0], grime: 0.55, sun: 0 },
  industrial: { label: 'Industrial', glow: [1.0, 0.60, 0.16], accent: [0.86, 0.64, 0.08], metal: [0.27, 0.27, 0.22], light: [1.0, 0.9, 0.74], grime: 1.0, sun: 0 },
  neon: { label: 'Neon', glow: [1.0, 0.16, 0.72], accent: [0.42, 0.14, 0.86], metal: [0.12, 0.12, 0.17], light: [0.72, 0.62, 1.0], grime: 0.35, sun: 0 },
};
const tech = {
  id: 'tech', label: 'Tech Base', variants: techVariants,
  env(v) { return { ambient: scale3(v.light, 0.10), sky: () => [0.01, 0.015, 0.03], fog: { color: scale3(v.glow, 0.05), density: 0.00035 }, sun: null }; },
  mat(h, v) {
    const g = gameplay(h); if (g) return g;
    const M = v.metal;
    if (h.role === 'light') return { alb: [0.1, 0.1, 0.1], emi: scale3(h.b.glow2 ? v.accent : v.glow, h.b.dim ? 1.7 : 4.0) };
    if (h.role === 'lamp') return { alb: [0.1, 0.1, 0.1], emi: scale3(v.light, 6) };
    if (h.role === 'glass') return { alb: [0.05, 0.08, 0.1], emi: scale3(v.glow, 0.5) };
    if (h.role === 'trim') return { alb: scale3(M, 1.75), emi: EM0 };
    if (h.role === 'rib') { const s = Math.abs(((h.v / 48) % 1 + 1) % 1 - 0.5) > 0.46 ? 0.6 : 1; return { alb: scale3(M, 1.35 * s), emi: EM0 }; }
    if (h.role === 'beam') return { alb: scale3(M, 0.55), emi: EM0 };
    if (h.role === 'crate') return { alb: [0.3, 0.33, 0.24], emi: EM0 };
    if (h.role === 'pillar') {
      const gr = Math.abs(((h.u / 16) % 1 + 1) % 1 - 0.5) > 0.42 ? 0.62 : 1;
      const band = h.zf > 96 && h.zf < 104 ? 1 : 0;
      return { alb: mix3(scale3(M, 1.2 * gr), v.accent, band), emi: EM0 };
    }
    if (h.role === 'step') {
      const nose = h.cls === 'floor' && (h.p[0] - 576) % 32 < 5 ? 1 : 0;
      return { alb: mix3(scale3(M, 1.25), [0.85, 0.66, 0.08], nose), emi: EM0 };
    }
    if (h.cls === 'floor' || h.cls === 'slope') {
      const t = bricks(h.u, h.v, 64, 64, false);
      let c = scale3(M, 0.62 + 0.1 * t.id);
      if (t.edge < 1.6) c = scale3(c, 0.45);
      const tread = (Math.floor(h.u / 8) + Math.floor(h.v / 8)) & 1;
      c = scale3(c, tread ? 1.0 : 0.93);
      // hazard chevrons along the lip of the platform and on the ramp: a gameplay cue the theme must keep
      const lip = (h.zf < 1 && h.p[2] > 90 && h.p[0] < 730) || h.cls === 'slope' && (h.p[1] < 604 || h.p[1] > 740);
      if (lip) c = ((Math.floor((h.p[0] + h.p[1]) / 12)) & 1) ? [0.82, 0.62, 0.06] : [0.05, 0.05, 0.05];
      const dirt = v.grime * sstep(0.35, 0.9, fbm(h.p, 0.012, 3)) * 0.5;
      return { alb: mix3(c, [0.05, 0.045, 0.04], dirt), emi: EM0 };
    }
    if (h.cls === 'ceil') {
      const t = bricks(h.u, h.v, 128, 128, false);
      return { alb: scale3(M, t.edge < 2 ? 0.25 : 0.42), emi: EM0 };
    }
    // walls: panels, a darker dado, an accent line, and grime that pools low, in corners and in streaks
    const t = bricks(h.u, h.zf, 128, 96, false);
    let c = scale3(M, (h.zf > 192 ? 1.22 : h.zf < 96 ? 0.86 : 1.0) * (0.94 + 0.12 * t.id));
    if (t.edge < 1.8) c = scale3(c, 0.4);
    else if (t.edge < 3.2) c = scale3(c, 1.25);
    if (h.zf > 99 && h.zf < 106) c = v.accent;
    const bolt = Math.hypot(Math.min(t.fu, 128 - t.fu) - 9, Math.min(t.fv, 96 - t.fv) - 9) < 2.4 ? 0.5 : 1;
    const streak = sstep(0.52, 0.8, vnoise(h.u * 0.09, h.p[2] * 0.006, 3.3)) * sstep(230, 60, h.zf);
    const low = sstep(40, 0, h.zf) * (0.5 + fbm(h.p, 0.03, 3));
    const grime = clamp01(v.grime * (0.55 * streak + 0.6 * low + 0.9 * (1 - h.ao)));
    return { alb: mix3(scale3(c, bolt), [0.06, 0.05, 0.04], grime * 0.75), emi: EM0 };
  },
  kit(sem, v, seed) {
    const out = [], lights = [], r = rng(seed);
    for (const w of sem.walls) {
      const { L } = run(w);
      out.push(wallBox(w, 0, L, 6, w.z0, w.z0 + 20, { role: 'trim' }));
      out.push(wallBox(w, 0, L, 2, w.z0 + 60, w.z0 + 64, { role: 'light', dim: true, noShadow: true }));
      out.push(wallBox(w, 0, L, 12, w.z1 - 18, w.z1, { role: 'trim' }));
      const n = Math.max(1, Math.round(L / 208));
      for (let i = 0; i < n; i++) {
        const s = (i + 0.5 + (r() - 0.5) * 0.12) * L / n;
        out.push(wallBox(w, s - 11, s + 11, 9, w.z0 + 20, w.z1 - 18, { role: 'rib' }));
        out.push(wallBox(w, s - 3, s + 3, 2, w.z0 + 96, w.z0 + 200, { role: 'light', noShadow: true, glow2: i % 2 === 1 }, 9));
      }
    }
    for (const p of sem.pillars) {
      out.push(pbox(p, 40, p.z0, p.z0 + 26, { role: 'trim' }));
      out.push(pbox(p, 40, p.z1 - 30, p.z1, { role: 'trim' }));
      for (const [ax, ay] of [[1, 0], [-1, 0], [0, 1], [0, -1]])
        out.push(box([p.c[0] + ax * 33 - (ax ? 1.5 : 2.5), p.c[1] + ay * 33 - (ay ? 1.5 : 2.5), 112],
          [p.c[0] + ax * 33 + (ax ? 1.5 : 2.5), p.c[1] + ay * 33 + (ay ? 1.5 : 2.5), 232], { kit: true, role: 'light', dim: true, noShadow: true }));
    }
    for (const x of [176, 432, 688, 944]) out.push(box([x - 12, 0, 292], [x + 12, 768, 320], { kit: true, role: 'beam' }));
    for (const x of [304, 560, 864]) for (const y of [128, 384, 640]) {
      out.push(box([x - 58, y - 20, 313], [x + 58, y + 20, 320], { kit: true, role: 'lamp', noShadow: true }));
      if (y !== 384 || x === 864) lights.push({ pos: [x, y, 292], color: v.light, radius: 520, power: 0.85 });
    }
    lights.push({ pos: [400, 384, 150], color: v.glow, radius: 420, power: 0.35, noShadow: true });
    lights.push({ pos: [480, 976, 168], color: v.light, radius: 380, power: 0.9 });
    lights.push({ pos: [832, 1024, 226], color: v.light, radius: 420, power: 0.8 });
    for (const d of sem.doors) {
      const mk = doorFrame(d, 18, 9, 22, { role: 'trim' }, out);
      out.push(mk(-d.w / 2 + 10, d.w / 2 - 10, d.h + 7, d.h + 14, { role: 'light', noShadow: true, glow2: true }));
    }
    const wn = sem.windows[0];
    for (const s of [-48, 0, 48]) out.push(box([1026, wn.c[1] + s - 3, wn.z0], [1036, wn.c[1] + s + 3, wn.z1], { kit: true, role: 'beam' }));
    return { brushes: out, lights };
  },
};

// ====================================================================== GOTHIC CATHEDRAL
const gothicVariants = {
  sanctified: { label: 'Sanctified', stone: [0.62, 0.55, 0.44], moss: 0.5, flame: [1.0, 0.56, 0.20], sun: 1.5, sunColor: [1.0, 0.9, 0.72], ambient: [0.10, 0.085, 0.07], fog: [0.10, 0.075, 0.05], cloth: [0.50, 0.05, 0.07], lit: 1 },
  ruined: { label: 'Ruined', stone: [0.47, 0.49, 0.47], moss: 2.2, flame: [0.5, 0.7, 1.0], sun: 1.1, sunColor: [0.55, 0.68, 1.0], ambient: [0.055, 0.07, 0.10], fog: [0.04, 0.06, 0.09], cloth: [0.16, 0.2, 0.26], lit: 0.25 },
  crypt: { label: 'Crypt', stone: [0.36, 0.38, 0.33], moss: 1.2, flame: [0.45, 1.0, 0.42], sun: 0, sunColor: [0, 0, 0], ambient: [0.04, 0.06, 0.045], fog: [0.02, 0.05, 0.03], cloth: [0.12, 0.1, 0.18], lit: 1 },
};
const gothic = {
  id: 'gothic', label: 'Cathedral', variants: gothicVariants,
  env(v) {
    return { ambient: v.ambient, fog: { color: v.fog, density: 0.0005 }, sky: (d) => scale3(v.sunColor, 0.5 + 0.5 * Math.max(0, d[2])),
      sun: v.sun ? { dir: norm([0.78, -0.12, 0.42]), color: v.sunColor, power: v.sun } : null };
  },
  mat(h, v) {
    const g = gameplay(h); if (g) return g;
    const S = v.stone;
    const mossAt = (amt) => clamp01(v.moss * amt * sstep(0.3, 0.62, fbm(h.p, 0.02, 4)));
    const MOSS = [0.16, 0.25, 0.09];
    if (h.role === 'flame') return { alb: [0.2, 0.1, 0.05], emi: scale3(v.flame, 9 * v.lit) };
    if (h.role === 'iron') return { alb: [0.07, 0.065, 0.06], emi: EM0 };
    if (h.role === 'cloth') {
      const b = h.b, fu = Math.abs(h.u - (Math.abs(h.n[0]) > 0.5 ? (b.min[1] + b.max[1]) / 2 : (b.min[0] + b.max[0]) / 2));
      const half = (Math.abs(h.n[0]) > 0.5 ? b.max[1] - b.min[1] : b.max[0] - b.min[0]) / 2;
      const border = fu > half - 6 || h.p[2] < b.min[2] + 6 ? 1 : 0;
      const em = Math.hypot(fu, h.p[2] - (b.min[2] + b.max[2]) / 2 - 10) < 16 && Math.hypot(fu, h.p[2] - (b.min[2] + b.max[2]) / 2 - 10) > 10 ? 1 : 0;
      const fold = 0.82 + 0.18 * Math.sin(h.u * 0.35);
      return { alb: scale3(mix3(v.cloth, [0.78, 0.58, 0.18], Math.max(border, em)), fold), emi: EM0 };
    }
    if (h.role === 'glass') {
      // stained glass: leaded cells, each a saturated pane, lit from outside
      const cu = (h.p[1] - 288) / 16, cv = (h.p[2] - 176) / 16;
      const lead = Math.min(Math.abs(cu - Math.round(cu)), Math.abs(cv - Math.round(cv))) < 0.09;
      const k = hash3(Math.floor(cu), Math.floor(cv), 5);
      const pal = [[0.85, 0.12, 0.12], [0.12, 0.25, 0.85], [0.95, 0.72, 0.1], [0.1, 0.6, 0.3], [0.6, 0.15, 0.7]][Math.floor(k * 5)];
      const rose = Math.hypot(h.p[1] - 384, h.p[2] - 236) < 34 ? [1.0, 0.85, 0.5] : pal;
      return lead ? { alb: [0.02, 0.02, 0.02], emi: EM0 } : { alb: rose, emi: scale3(rose, v.sun ? 2.6 : 0.25), tint: rose };
    }
    if (h.role === 'beam') { const gr = 0.8 + 0.2 * vnoise(h.p[0] * 0.3, h.p[1] * 0.02, h.p[2] * 0.3); return { alb: scale3([0.19, 0.12, 0.07], gr), emi: EM0 }; }
    if (h.role === 'trim' || h.role === 'trim2') {
      const c = scale3(S, h.role === 'trim' ? 1.16 : 1.05);
      const dent = h.role === 'trim' && h.cls === 'wall' && Math.abs(((h.u / 14) % 1 + 1) % 1 - 0.5) > 0.3 ? 0.84 : 1;
      return { alb: mix3(scale3(c, dent), MOSS, mossAt(sstep(60, 0, h.zf) * 0.8 + (1 - h.ao) * 0.6)), emi: EM0 };
    }
    if (h.role === 'pillar') {
      const fl = 0.86 + 0.14 * Math.cos(h.u * Math.PI / 8);
      const t = bricks(h.u, h.zf, 64, 48, false);
      const c = scale3(S, (1.06 + 0.06 * t.id) * fl * (t.fv < 1.2 ? 0.6 : 1));
      return { alb: mix3(c, MOSS, mossAt(sstep(70, 0, h.zf))), emi: EM0 };
    }
    if (h.role === 'step') {
      const worn = h.cls === 'floor' ? 0.9 + 0.2 * sstep(60, 0, Math.abs(h.p[1] - 384)) : 0.85;
      return { alb: scale3(S, 0.95 * worn), emi: EM0 };
    }
    if (h.cls === 'floor' || h.cls === 'slope') {
      // diagonal marble checker with a plain border course against the walls
      const a = (h.u + h.v) / 90.5, b = (h.u - h.v) / 90.5;
      const dark = (Math.floor(a) + Math.floor(b)) & 1;
      const e = Math.min(Math.abs(a - Math.round(a)), Math.abs(b - Math.round(b)));
      let c = dark ? [0.13, 0.11, 0.105] : scale3(S, 1.08);
      c = scale3(c, 0.9 + 0.2 * fbm(h.p, 0.05, 3));
      if (e < 0.018) c = scale3(c, 0.5);
      const wear = sstep(0.45, 0.75, fbm(h.p, 0.008, 3)) * 0.35;
      c = mix3(c, scale3(S, 0.55), wear);
      return { alb: mix3(c, MOSS, mossAt((1 - h.ao) * 1.3)), emi: EM0 };
    }
    if (h.cls === 'ceil') {
      const t = bricks(h.u, h.v, 96, 48, true);
      return { alb: scale3(S, (0.42 + 0.08 * t.id) * (t.edge < 1.5 ? 0.6 : 1)), emi: EM0 };
    }
    // walls: ashlar in running bond, a heavier base course, moss creeping up from the floor and corners
    const base = h.zf < 36;
    const t = base ? bricks(h.u, h.zf, 96, 36, true) : bricks(h.u, h.zf - 36, 64, 32, true);
    let c = scale3(S, (base ? 0.8 : 1.0) * (0.86 + 0.26 * t.id));
    c = scale3(c, 0.93 + 0.14 * fbm(h.p, 0.11, 2));
    if (t.edge < 1.5) c = scale3(S, 0.42);
    const damp = sstep(0.5, 0.78, vnoise(h.u * 0.05, h.p[2] * 0.008, 9.1)) * sstep(300, 120, h.zf) * 0.35;
    c = mix3(c, scale3(S, 0.5), damp);
    return { alb: mix3(c, MOSS, mossAt(sstep(88, 4, h.zf) + (1 - h.ao) * 0.9)), emi: EM0 };
  },
  kit(sem, v, seed) {
    const out = [], lights = [], r = rng(seed);
    for (const w of sem.walls) {
      const { L } = run(w);
      out.push(wallBox(w, 0, L, 8, w.z0, w.z0 + 36, { role: 'trim' }));
      out.push(wallBox(w, 0, L, 5, w.z0 + 148, w.z0 + 157, { role: 'trim' }));
      out.push(wallBox(w, 0, L, 10, w.z1 - 34, w.z1 - 18, { role: 'trim' }));
      out.push(wallBox(w, 0, L, 18, w.z1 - 18, w.z1, { role: 'trim' }));
      const n = Math.round(L / 256);
      for (let i = 1; i < n; i++) {
        const s = i * L / n;
        out.push(wallBox(w, s - 16, s + 16, 9, w.z0 + 36, w.z1 - 46, { role: 'trim2' }));
        out.push(wallBox(w, s - 22, s + 22, 14, w.z1 - 46, w.z1 - 34, { role: 'trim' }));
        if (w.space === 'hall' && r() < 0.75)
          sconce(out, lights, wallPoint(w, s, 12, w.z0 + 132), w.n, 'iron', 'flame', v.flame, 330, 1.15 * v.lit);
      }
    }
    for (const p of sem.pillars) {
      out.push(pbox(p, 42, p.z0, p.z0 + 14, { role: 'trim' }));
      out.push(pbox(p, 38, p.z0 + 14, p.z0 + 34, { role: 'trim' }));
      out.push(pbox(p, 38, p.z1 - 58, p.z1 - 40, { role: 'trim' }));
      out.push(pbox(p, 44, p.z1 - 40, p.z1, { role: 'trim' }));
      for (const [ax, ay] of [[1, 1], [-1, 1], [1, -1], [-1, -1]])
        out.push(prism([p.c[0] + ax * 32, p.c[1] + ay * 32, (p.z0 + p.z1) / 2 - 10], 7, (p.z1 - p.z0) / 2 - 46, 8, 'z', { kit: true, role: 'trim2' }));
    }
    sem.pillars.forEach((p) => {
      const n = r() < 0.5 ? [-1, 0] : [0, p.c[1] < 384 ? 1 : -1];
      sconce(out, lights, [p.c[0] + n[0] * 36, p.c[1] + n[1] * 36, 150], n, 'iron', 'flame', v.flame, 360, 1.25 * v.lit);
    });
    // ribs: beams from pillar line to pillar line, carried on the walls
    for (const x of [224, 512]) out.push(box([x - 14, 0, 284], [x + 14, 768, 320], { kit: true, role: 'beam' }));
    for (const y of [176, 592]) out.push(box([0, y - 14, 290], [1024, y + 14, 320], { kit: true, role: 'beam' }));
    for (const d of sem.doors) {
      const mk = doorFrame(d, 20, 10, 18, { role: 'trim' }, out);
      // a pointed gable over the lintel: one block cut by two sloping planes
      const gb = mk(-d.w / 2 - 20, d.w / 2 + 20, d.h + 18, d.h + 18 + 84, { role: 'trim2' });
      const apex = [d.c[0] + d.n[0] * 5, d.c[1] + d.n[1] * 5, d.h + 18 + 84];
      clip(gb, [d.along[0] * 0.78, d.along[1] * 0.78, 0.62], apex);
      clip(gb, [-d.along[0] * 0.78, -d.along[1] * 0.78, 0.62], apex);
      out.push(gb);
    }
    const wn = sem.windows[0];
    for (const s of [-32, 32]) out.push(box([1026, wn.c[1] + s - 3, wn.z0], [1037, wn.c[1] + s + 3, wn.z1], { kit: true, role: 'iron' }));
    out.push(box([1014, wn.c[1] - 108, wn.z0 - 12], [1024, wn.c[1] + 108, wn.z0], { kit: true, role: 'trim' }));
    out.push(box([1016, wn.c[1] - 108, wn.z1], [1024, wn.c[1] + 108, wn.z1 + 10], { kit: true, role: 'trim' }));
    // banners: cloth is 'soft' decoration, allowed to hang clear of the wall
    const eastWall = sem.walls[3], northB = sem.walls[1];
    for (const s of [126 + r() * 20, 620 + r() * 20]) out.push(wallBox(eastWall, s - 36, s + 36, 2, 136, 286, { role: 'cloth', noShadow: true }, 3));
    out.push(wallBox(northB, 120, 184, 2, 176, 296, { role: 'cloth', noShadow: true }, 3));
    lights.push({ pos: [480, 976, 150], color: v.flame, radius: 340, power: 1.0 * v.lit });
    lights.push({ pos: [832, 1024, 200], color: v.flame, radius: 380, power: 1.0 * v.lit });
    return { brushes: out, lights };
  },
};

// ====================================================================== HELL
const hellVariants = {
  brimstone: { label: 'Brimstone', rock: [0.21, 0.115, 0.095], lava: [1.0, 0.36, 0.06], rune: [1.0, 0.14, 0.05], ambient: [0.10, 0.05, 0.04], fog: [0.09, 0.025, 0.012] },
  obsidian: { label: 'Obsidian Temple', rock: [0.075, 0.07, 0.10], lava: [0.38, 1.0, 0.22], rune: [0.55, 1.0, 0.3], ambient: [0.025, 0.05, 0.035], fog: [0.02, 0.08, 0.03] },
  ashen: { label: 'Ashen', rock: [0.24, 0.22, 0.21], lava: [1.0, 0.55, 0.2], rune: [1.0, 0.7, 0.3], ambient: [0.08, 0.07, 0.065], fog: [0.1, 0.09, 0.08] },
};
const hell = {
  id: 'hell', label: 'Infernal', variants: hellVariants,
  env(v) { return { ambient: v.ambient, fog: { color: v.fog, density: 0.00038 }, sky: () => scale3(v.lava, 0.35), sun: null }; },
  mat(h, v) {
    const g = gameplay(h); if (g) return g;
    const R = v.rock;
    if (h.role === 'light' || h.role === 'flame') return { alb: [0.1, 0.02, 0.01], emi: scale3(v.lava, 4.2 * (0.6 + 0.8 * fbm(h.p, 0.05, 2))) };
    if (h.role === 'glass') return { alb: [0.2, 0.02, 0.02], emi: scale3(v.lava, 1.6) };
    if (h.role === 'iron') return { alb: [0.045, 0.04, 0.045], emi: EM0 };
    if (h.role === 'spike') {
      const b = h.b, tip = clamp01(Math.abs(h.p[2] - (b.tipZ || b.min[2])) < 12 ? 1 : 0);
      return { alb: mix3([0.42, 0.37, 0.3], [0.3, 0.05, 0.03], tip), emi: EM0 };
    }
    if (h.role === 'rune') return { alb: scale3(R, 0.6), emi: scale3(v.rune, 1.8 * glyph(h.u, h.p[2], 10, 13, 3)) };
    const veins = (scaleN, zmax) => {
      const n = fbm([h.p[0] + 31, h.p[1] - 17, h.p[2] * 1.3], scaleN, 3);
      return (1 - sstep(0.0, 0.012, Math.abs(n - 0.5))) * sstep(zmax, zmax * 0.25, h.zf);
    };
    if (h.role === 'pillar') {
      const band = h.zf > 128 && h.zf < 146 ? glyph(h.u, h.zf - 128, 9, 18, 7) : 0;
      const c = scale3(R, 0.8 + 0.5 * fbm(h.p, 0.06, 3));
      return { alb: c, emi: scale3(v.rune, band * 1.5 + veins(0.03, 110) * 1.4) };
    }
    if (h.role === 'trim') return { alb: scale3(R, 0.75 + 0.6 * fbm(h.p, 0.07, 3)), emi: scale3(v.lava, veins(0.035, 80) * 2) };
    if (h.cls === 'floor' || h.cls === 'slope' || h.role === 'step') {
      if (h.cls === 'wall') return { alb: scale3(R, 0.9), emi: EM0 };
      const t = bricks(h.u + 40 * vnoise(h.v * 0.01, 1, 1), h.v, 128, 96, true);
      let c = scale3([0.06, 0.055, 0.065], 0.8 + 0.5 * t.id);
      const seam = 1 - sstep(0.5, 3.0, t.edge);
      const glow = seam * sstep(0.4, 0.7, fbm(h.p, 0.006, 2));
      const pg = h.p[2] < 1 ? pentagram(h.p[0], h.p[1], 400, 384, 132) : 0;
      if (seam > 0.5) c = scale3(c, 0.4);
      return { alb: c, emi: add3(scale3(v.lava, glow * 2.0), scale3(v.rune, pg * 2.6)) };
    }
    if (h.cls === 'ceil') return { alb: scale3(R, 0.45 + 0.3 * fbm(h.p, 0.03, 3)), emi: EM0 };
    const t = bricks(h.u + 26 * vnoise(h.zf * 0.02, 2, 2), h.zf, 112, 64, true);
    let c = scale3(R, 0.7 + 0.5 * t.id + 0.4 * fbm(h.p, 0.05, 3));
    if (t.edge < 2.2) c = scale3(c, 0.35);
    const soot = sstep(200, 320, h.zf) * 0.5;
    return { alb: mix3(c, [0.02, 0.015, 0.015], soot), emi: scale3(v.lava, veins(0.016, 150) * 2.0) };
  },
  kit(sem, v, seed) {
    const out = [], lights = [], r = rng(seed);
    for (const w of sem.walls) {
      const { L } = run(w);
      out.push(wallBox(w, 0, L, 12, w.z0, w.z0 + 1.2, { role: 'light', noShadow: true }));
      const n = Math.max(1, Math.round(L / 170));
      for (let i = 0; i < n; i++) {
        const s = (i + 0.5 + (r() - 0.5) * 0.3) * L / n, hw = 26 + r() * 22, hh = 60 + r() * 70;
        const b = wallBox(w, s - hw, s + hw, 10, w.z0, w.z0 + hh, { role: 'trim' });
        clip(b, [w.n[0] * 0.96, w.n[1] * 0.96, 0.28], wallPoint(w, s, 10, w.z0));
        const rr = run(w);
        clip(b, [rr.dir[0] * 0.8, rr.dir[1] * 0.8, 0.6], wallPoint(w, s + hw, 0, w.z0 + hh * 0.3));
        clip(b, [-rr.dir[0] * 0.8, -rr.dir[1] * 0.8, 0.6], wallPoint(w, s - hw, 0, w.z0 + hh * 0.45));
        out.push(b);
      }
      if (w.space === 'hall') for (let s = 150; s < L - 60; s += 300)
        lights.push({ pos: wallPoint(w, s, 40, w.z0 + 36), color: v.lava, radius: 330, power: 1.0 });
    }
    for (let x = 96; x < 1000; x += 132) for (let y = 90; y < 720; y += 124) {
      const jx = x + (r() - 0.5) * 70, jy = y + (r() - 0.5) * 70, hh = 22 + r() * 36;
      const s = spike([jx, jy, 320], 9 + r() * 7, -hh, { kit: true, role: 'spike', tipZ: 320 - hh });
      out.push(s);
    }
    for (const p of sem.pillars) {
      out.push(pbox(p, 39, p.z0, p.z0 + 10, { role: 'trim' }));
      for (const [ax, ay] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
        const hh = 34 + r() * 26;
        out.push(spike([p.c[0] + ax * 38, p.c[1] + ay * 38, p.z0], 8, hh, { kit: true, role: 'spike', tipZ: p.z0 + hh }));
        out.push(spike([p.c[0] + ax * 38, p.c[1] + ay * 38, p.z1], 9, -(30 + r() * 20), { kit: true, role: 'spike', tipZ: p.z1 - 40 }));
      }
      out.push(pbox(p, 40, p.z1 - 16, p.z1, { role: 'trim' }));
    }
    for (const d of sem.doors) {
      const mk = doorFrame(d, 22, 10, 30, { role: 'trim' }, out);
      out.push(mk(-d.w / 2 - 8, d.w / 2 + 8, d.h + 30, d.h + 56, { role: 'rune', noShadow: true }));
      for (const s of [-1, 1]) {
        const hb = mk(s * (d.w / 2 + 2) - 14, s * (d.w / 2 + 2) + 14, d.h + 56, d.h + 120, { role: 'spike', tipZ: d.h + 120 });
        const tip = [d.c[0] + d.along[0] * s * (d.w / 2 + 24) + d.n[0] * 5, d.c[1] + d.along[1] * s * (d.w / 2 + 24) + d.n[1] * 5, d.h + 120];
        clip(hb, [d.along[0] * s * 0.95, d.along[1] * s * 0.95, 0.3], tip);
        clip(hb, [-d.along[0] * s * 0.8, -d.along[1] * s * 0.8, 0.6], tip);
        out.push(hb);
      }
    }
    const wn = sem.windows[0];
    for (const s of [-64, -32, 0, 32, 64]) out.push(box([1026, wn.c[1] + s - 2.5, wn.z0], [1034, wn.c[1] + s + 2.5, wn.z1], { kit: true, role: 'iron' }));
    lights.push({ pos: [400, 384, 70], color: v.rune, radius: 360, power: 0.6, noShadow: true });
    lights.push({ pos: [400, 384, 300], color: [0.9, 0.55, 0.4], radius: 640, power: 0.55 });
    lights.push({ pos: [864, 384, 250], color: v.lava, radius: 460, power: 0.9 });
    lights.push({ pos: [480, 976, 120], color: v.lava, radius: 340, power: 0.9 });
    lights.push({ pos: [832, 1024, 160], color: v.lava, radius: 380, power: 0.8 });
    return { brushes: out, lights };
  },
};
const add3 = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];

// ====================================================================== STEAMPUNK
const steamVariants = {
  brassworks: { label: 'Brassworks', brass: [0.66, 0.44, 0.15], paint: [0.11, 0.19, 0.16], patina: 0.45, lamp: [1.0, 0.68, 0.28], ambient: [0.09, 0.07, 0.045], fog: [0.09, 0.065, 0.035], sun: 0.7 },
  foundry: { label: 'Foundry', brass: [0.40, 0.27, 0.14], paint: [0.10, 0.09, 0.085], patina: 0.15, lamp: [1.0, 0.42, 0.10], ambient: [0.07, 0.04, 0.025], fog: [0.11, 0.05, 0.02], sun: 0 },
  verdigris: { label: 'Verdigris', brass: [0.52, 0.42, 0.20], paint: [0.09, 0.17, 0.19], patina: 1.5, lamp: [0.62, 1.0, 0.86], ambient: [0.05, 0.08, 0.075], fog: [0.03, 0.08, 0.075], sun: 0.5 },
};
const steam = {
  id: 'steam', label: 'Steampunk', variants: steamVariants,
  env(v) {
    return { ambient: v.ambient, fog: { color: v.fog, density: 0.00055 }, sky: () => [0.75, 0.6, 0.4],
      sun: v.sun ? { dir: norm([0.78, -0.12, 0.42]), color: [1.0, 0.82, 0.55], power: v.sun } : null };
  },
  mat(h, v) {
    const g = gameplay(h); if (g) return g;
    const BR = v.brass, PAT = [0.20, 0.48, 0.40];
    const pat = (k) => clamp01(v.patina * k * sstep(0.35, 0.65, fbm(h.p, 0.025, 4)));
    const sheen = 0.75 + 0.5 * Math.pow(Math.abs(h.n[2] * 0.5 + h.n[0] * 0.6 + h.n[1] * 0.4), 2);
    if (h.role === 'flame') return { alb: [0.2, 0.15, 0.1], emi: scale3(v.lamp, 9) };
    if (h.role === 'glass') return { alb: [0.3, 0.22, 0.08], emi: scale3([1.0, 0.7, 0.3], v.sun ? 1.6 : 0.3), tint: [1.0, 0.78, 0.45] };
    if (h.role === 'brass') return { alb: mix3(scale3(BR, sheen * 1.15), PAT, pat(0.7 + (1 - h.ao))), emi: EM0 };
    if (h.role === 'copper') return { alb: mix3(scale3([0.62, 0.30, 0.16], sheen), PAT, pat(0.9 + (1 - h.ao))), emi: EM0 };
    if (h.role === 'iron' || h.role === 'beam') {
      const riv = Math.hypot(((h.u / 24) % 1 + 1) % 1 - 0.5, ((h.v / 24) % 1 + 1) % 1 - 0.5) < 0.1 ? 1.7 : 1;
      return { alb: scale3([0.075, 0.075, 0.08], riv), emi: EM0 };
    }
    if (h.role === 'wood') {
      const pl = bricks(h.u, h.zf, 26, 400, false);
      const gr = 0.8 + 0.3 * vnoise(h.u * 0.35, h.zf * 0.02, 4.4);
      const c = scale3([0.25, 0.115, 0.06], (0.85 + 0.3 * pl.id) * gr * (pl.fu < 1.2 ? 0.5 : 1));
      return { alb: c, emi: EM0 };
    }
    if (h.role === 'pillar') {
      const fl = 0.8 + 0.2 * Math.cos(h.u * Math.PI / 6.4);
      return { alb: scale3(v.paint, 1.25 * fl), emi: EM0 };
    }
    if (h.role === 'step') {
      const plate = ((Math.floor((h.u + h.v) / 6) + Math.floor((h.u - h.v) / 6)) & 1) ? 1 : 0.8;
      return { alb: scale3([0.12, 0.12, 0.125], plate * (h.cls === 'floor' ? 1.3 : 1)), emi: EM0 };
    }
    if (h.cls === 'floor' || h.cls === 'slope') {
      const pl = bricks(h.v, h.u, 30, 300, true);
      const gr = 0.82 + 0.3 * vnoise(h.u * 0.015, h.v * 0.4, 2.2);
      let c = scale3([0.33, 0.20, 0.105], (0.8 + 0.35 * pl.id) * gr);
      if (pl.edge < 1.1) c = scale3(c, 0.4);
      const wear = sstep(0.45, 0.72, fbm(h.p, 0.007, 3)) * 0.3;
      return { alb: mix3(c, [0.42, 0.33, 0.24], wear), emi: EM0 };
    }
    if (h.cls === 'ceil') {
      const t = bricks(h.u, h.v, 96, 96, false);
      const riv = Math.hypot(Math.min(t.fu, 96 - t.fu) - 8, Math.min(t.fv, 96 - t.fv) - 8) < 2.5 ? 1.8 : 1;
      return { alb: scale3([0.07, 0.07, 0.075], (t.edge < 2 ? 0.5 : 1) * riv), emi: EM0 };
    }
    // walls: riveted plate above the wainscot, painted iron below it, verdigris blooming from the top and corners
    if (h.zf < 96) {
      const t = bricks(h.u, h.zf, 48, 96, false);
      return { alb: scale3(v.paint, (0.85 + 0.2 * t.id) * (t.edge < 1.5 ? 0.5 : 1)), emi: EM0 };
    }
    const t = bricks(h.u, h.zf - 96, 96, 80, true);
    const riv = Math.hypot(Math.min(t.fu, 96 - t.fu) - 7, Math.min(t.fv, 80 - t.fv) - 7) < 2.6;
    let c = scale3(BR, (0.78 + 0.3 * t.id) * (0.9 + 0.2 * fbm(h.p, 0.2, 2)));
    if (t.edge < 1.6) c = scale3(c, 0.35);
    if (riv) c = scale3(BR, 1.5);
    const run2 = sstep(0.5, 0.8, vnoise(h.u * 0.07, h.p[2] * 0.007, 5.5)) * 0.6;
    return { alb: mix3(c, PAT, pat(sstep(140, 300, h.zf) * 0.9 + run2 + (1 - h.ao) * 1.2)), emi: EM0 };
  },
  kit(sem, v, seed) {
    const out = [], lights = [], r = rng(seed);
    for (const w of sem.walls) {
      const { L } = run(w), rr = run(w), ax = Math.abs(rr.dir[0]) > 0.5 ? 'x' : 'y';
      out.push(wallBox(w, 0, L, 5, w.z0, w.z0 + 90, { role: 'wood' }));
      out.push(wallBox(w, 0, L, 8, w.z0 + 90, w.z0 + 98, { role: 'brass' }));
      out.push(wallBox(w, 0, L, 7, w.z0, w.z0 + 12, { role: 'iron' }));
      // two pipe runs under the cornice, flanged at intervals
      for (const [zz, rad, role] of [[w.z1 - 52, 9, 'copper'], [w.z1 - 78, 6, 'brass']]) {
        const mid = wallPoint(w, L / 2, rad + 5, zz);
        out.push(prism(mid, rad, L / 2, 8, ax, { kit: true, role }));
        for (let s = 48 + r() * 30; s < L - 30; s += 128)
          out.push(prism(wallPoint(w, s, rad + 5, zz), rad + 4, 4, 8, ax, { kit: true, role: 'brass' }));
      }
      const n = Math.round(L / 256);
      for (let i = 1; i < n; i++) {
        const s = i * L / n;
        out.push(wallBox(w, s - 9, s + 9, 8, w.z0 + 98, w.z1 - 96, { role: 'iron' }));
        if (w.space === 'hall') sconce(out, lights, wallPoint(w, s, 13, w.z0 + 150), w.n, 'brass', 'flame', v.lamp, 340, 1.1);
      }
    }
    // a gear train on the north wall, right of the door
    const nb = sem.walls[1];
    for (const [s, zz, rad] of [[150, 214, 44], [214, 250, 28], [236, 200, 18]]) {
      out.push(prism(wallPoint(nb, s, 5, zz), rad, 4, 14, 'y', { kit: true, role: 'brass' }));
      out.push(prism(wallPoint(nb, s, 8, zz), rad * 0.3, 7, 8, 'y', { kit: true, role: 'copper' }));
    }
    for (const p of sem.pillars) {
      for (const [z0, z1] of [[p.z0, p.z0 + 20], [150, 162], [p.z1 - 28, p.z1]]) out.push(pbox(p, 38, z0, z1, { role: 'brass' }));
      const n = r() < 0.5 ? [-1, 0] : [0, p.c[1] < 384 ? 1 : -1];
      out.push(prism([p.c[0] - n[1] * 20 + n[0] * 39, p.c[1] - n[0] * 20 + n[1] * 39, 160], 5, 160, 8, 'z', { kit: true, role: 'copper' }));
      sconce(out, lights, [p.c[0] + n[0] * 37, p.c[1] + n[1] * 37, 138], n, 'brass', 'flame', v.lamp, 350, 1.2);
    }
    for (const x of [176, 432, 688, 944]) {
      out.push(box([x - 10, 0, 286], [x + 10, 768, 296], { kit: true, role: 'beam' }));
      out.push(box([x - 4, 0, 296], [x + 4, 768, 320], { kit: true, role: 'beam' }));
    }
    for (const d of sem.doors) {
      const mk = doorFrame(d, 16, 8, 20, { role: 'iron' }, out);
      out.push(mk(-d.w / 2 + 14, d.w / 2 - 14, d.h + 26, d.h + 50, { role: 'brass' }));
    }
    const wn = sem.windows[0];
    for (const s of [-48, 0, 48]) out.push(box([1026, wn.c[1] + s - 2.5, wn.z0], [1036, wn.c[1] + s + 2.5, wn.z1], { kit: true, role: 'brass' }));
    out.push(box([1026, wn.c[1] - 96, 230], [1036, wn.c[1] + 96, 235], { kit: true, role: 'brass' }));
    lights.push({ pos: [480, 976, 150], color: v.lamp, radius: 340, power: 1.0 });
    lights.push({ pos: [832, 1024, 200], color: v.lamp, radius: 380, power: 1.0 });
    lights.push({ pos: [864, 384, 270], color: v.lamp, radius: 420, power: 0.5 });
    return { brushes: out, lights };
  },
};

// ====================================================================== lighter themes (gallery cards)
// Palette-and-pattern themes on a shared plain kit: enough to show range in the theme gallery.
function plainKit(roles, lamp, lampPower) {
  return (sem, v, seed) => {
    const out = [], lights = [], r = rng(seed);
    for (const w of sem.walls) {
      const { L } = run(w);
      out.push(wallBox(w, 0, L, 8, w.z0, w.z0 + 30, { role: roles.trim }));
      out.push(wallBox(w, 0, L, 14, w.z1 - 22, w.z1, { role: roles.trim }));
      const n = Math.round(L / 256);
      for (let i = 1; i < n; i++) {
        const s = i * L / n;
        out.push(wallBox(w, s - 14, s + 14, 9, w.z0 + 30, w.z1 - 22, { role: roles.rib }));
        if (w.space === 'hall' && r() < 0.8) sconce(out, lights, wallPoint(w, s, 13, w.z0 + 140), w.n, roles.metal, 'flame', lamp, 340, lampPower);
      }
    }
    sem.pillars.forEach((p, i) => {
      out.push(pbox(p, 42, p.z0, p.z0 + 28, { role: roles.trim }));
      out.push(pbox(p, 44, p.z1 - 36, p.z1, { role: roles.trim }));
      const n = i % 2 ? [-1, 0] : [0, p.c[1] < 384 ? 1 : -1];
      sconce(out, lights, [p.c[0] + n[0] * 36, p.c[1] + n[1] * 36, 146], n, roles.metal, 'flame', lamp, 360, lampPower);
    });
    for (const x of [224, 512, 800]) out.push(box([x - 14, 0, 290], [x + 14, 768, 320], { kit: true, role: roles.beam }));
    for (const d of sem.doors) doorFrame(d, 20, 10, 24, { role: roles.trim }, out);
    lights.push({ pos: [480, 976, 150], color: lamp, radius: 340, power: lampPower });
    lights.push({ pos: [832, 1024, 200], color: lamp, radius: 380, power: lampPower });
    return { brushes: out, lights };
  };
}
function simpleTheme(id, label, P) {
  return {
    id, label, variants: { base: Object.assign({ label: 'Base' }, P) },
    env(v) { return { ambient: v.ambient, fog: { color: v.fog, density: 0.0005 }, sky: () => v.sky, sun: v.sun ? { dir: norm([0.78, -0.12, 0.42]), color: v.sunColor, power: v.sun } : null }; },
    mat(h, v) {
      const g = gameplay(h); if (g) return g;
      if (h.role === 'flame') return { alb: [0.1, 0.1, 0.1], emi: scale3(v.lamp, 9) };
      if (h.role === 'glass') return { alb: scale3(v.sky, 0.3), emi: scale3(v.sky, 1.2) };
      return v.surface(h, v);
    },
    kit: plainKit(P.roles, P.lamp, P.lampPower || 1.15),
  };
}
const egypt = simpleTheme('egypt', 'Sandstone Temple', {
  ambient: [0.12, 0.09, 0.055], fog: [0.12, 0.085, 0.045], sky: [0.95, 0.8, 0.55], sun: 1.9, sunColor: [1.0, 0.86, 0.62], lamp: [1.0, 0.62, 0.22],
  roles: { trim: 'trim', rib: 'trim2', beam: 'trim', metal: 'gold' },
  surface(h) {
    const S = [0.74, 0.58, 0.36];
    if (h.role === 'gold') return { alb: [0.85, 0.6, 0.16], emi: EM0 };
    if (h.role === 'trim') { const gl = h.cls === 'wall' ? glyph(h.u, h.zf, 15, 24, 2) : 0; return { alb: mix3(scale3(S, 1.15), [0.12, 0.3, 0.55], gl * 0.75), emi: EM0 }; }
    if (h.cls === 'floor' || h.cls === 'slope') { const t = bricks(h.u, h.v, 96, 96, true); return { alb: scale3(S, (0.7 + 0.2 * t.id) * (t.edge < 1.5 ? 0.55 : 1) * (0.9 + 0.2 * fbm(h.p, 0.03, 3))), emi: EM0 }; }
    if (h.cls === 'ceil') return { alb: scale3(S, 0.4), emi: EM0 };
    const t = bricks(h.u, h.zf, 128, 64, true);
    let c = scale3(S, (0.85 + 0.25 * t.id) * (t.edge < 1.6 ? 0.5 : 1) * (0.92 + 0.16 * fbm(h.p, 0.09, 2)));
    if (h.role !== 'pillar' && h.zf > 100 && h.zf < 148 && glyph(h.u, h.zf - 100, 16, 24, 4)) c = scale3(c, 0.55);
    if (h.role === 'pillar' && h.zf > 240) c = mix3(c, [0.1, 0.32, 0.55], Math.floor(h.zf / 12) & 1 ? 0.8 : 0);
    const sand = sstep(30, 0, h.zf) * sstep(0.4, 0.6, fbm(h.p, 0.03, 3));
    return { alb: mix3(c, [0.86, 0.72, 0.5], sand), emi: EM0 };
  },
});
const ice = simpleTheme('ice', 'Frozen Keep', {
  ambient: [0.07, 0.10, 0.14], fog: [0.10, 0.16, 0.22], sky: [0.6, 0.78, 0.95], sun: 1.2, sunColor: [0.75, 0.88, 1.0], lamp: [0.45, 0.85, 1.0],
  roles: { trim: 'trim', rib: 'trim', beam: 'trim', metal: 'iron' },
  surface(h) {
    const frost = clamp01((h.cls === 'floor' ? 0.35 : sstep(200, 320, h.zf) + sstep(50, 0, h.zf)) * 1.1 * sstep(0.3, 0.6, fbm(h.p, 0.02, 4)) + (1 - h.ao) * 0.7);
    if (h.role === 'iron') return { alb: [0.08, 0.1, 0.12], emi: EM0 };
    if (h.cls === 'floor' || h.cls === 'slope') {
      const crack = 1 - sstep(0, 0.02, Math.abs(fbm(h.p, 0.012, 3) - 0.5));
      return { alb: mix3([0.13, 0.26, 0.36], [0.86, 0.93, 0.98], Math.max(crack * 0.8, frost)), emi: scale3([0.1, 0.3, 0.45], 0.25) };
    }
    const t = bricks(h.u, h.zf, 80, 44, true);
    const c = scale3([0.34, 0.44, 0.52], (0.8 + 0.3 * t.id) * (t.edge < 1.6 ? 0.55 : 1) * (h.role === 'trim' ? 1.25 : 1) * (h.cls === 'ceil' ? 0.5 : 1));
    return { alb: mix3(c, [0.88, 0.94, 0.98], frost), emi: EM0 };
  },
});
const hive = simpleTheme('hive', 'Biomech Hive', {
  ambient: [0.045, 0.03, 0.06], fog: [0.05, 0.02, 0.07], sky: [0.3, 0.9, 0.5], sun: 0, sunColor: [0, 0, 0], lamp: [0.35, 1.0, 0.55],
  roles: { trim: 'trim', rib: 'trim', beam: 'trim', metal: 'trim' },
  surface(h, v) {
    const w = fbm([h.p[0] + 40 * vnoise(h.p[2] * 0.02, h.p[1] * 0.02, 1), h.p[1], h.p[2] * 0.6], 0.022, 4);
    const ridge = 1 - Math.abs(w - 0.5) * 2;
    const vein = (1 - sstep(0, 0.03, Math.abs(fbm(h.p, 0.014, 3) - 0.5))) * (h.cls === 'ceil' ? 0.3 : 1);
    const c = scale3(h.role === 'trim' ? [0.2, 0.12, 0.2] : [0.13, 0.075, 0.15], 0.5 + 1.1 * ridge * ridge);
    return { alb: h.cls === 'floor' ? scale3(c, 0.8) : c, emi: scale3(v.lamp, vein * 2.2) };
  },
});
const castle = simpleTheme('castle', 'Stone Keep', {
  ambient: [0.085, 0.08, 0.075], fog: [0.07, 0.07, 0.075], sky: [0.7, 0.8, 0.95], sun: 1.4, sunColor: [1.0, 0.95, 0.85], lamp: [1.0, 0.58, 0.2],
  roles: { trim: 'trim', rib: 'trim', beam: 'wood', metal: 'iron' },
  surface(h) {
    const S = [0.42, 0.41, 0.39];
    if (h.role === 'iron') return { alb: [0.06, 0.06, 0.06], emi: EM0 };
    if (h.role === 'wood') return { alb: scale3([0.2, 0.125, 0.07], 0.8 + 0.3 * vnoise(h.p[0] * 0.3, h.p[1] * 0.02, h.p[2] * 0.3)), emi: EM0 };
    if (h.cls === 'floor' || h.cls === 'slope') {
      const t = bricks(h.u + 14 * vnoise(h.v * 0.03, 3, 3), h.v, 56, 40, true);
      const dirt = sstep(0.4, 0.7, fbm(h.p, 0.01, 3)) * 0.4 + (1 - h.ao) * 0.5;
      return { alb: mix3(scale3(S, (0.6 + 0.4 * t.id) * (t.edge < 2.4 ? 0.4 : 1)), [0.16, 0.12, 0.08], clamp01(dirt)), emi: EM0 };
    }
    if (h.cls === 'ceil') return { alb: scale3([0.2, 0.125, 0.07], 0.75), emi: EM0 };
    const t = bricks(h.u + 10 * vnoise(h.zf * 0.04, 5, 5), h.zf, 72, 36, true);
    let c = scale3(S, (0.75 + 0.4 * t.id) * (t.edge < 2 ? 0.45 : 1) * (h.role === 'trim' ? 1.2 : 1));
    const moss = clamp01((sstep(70, 0, h.zf) + (1 - h.ao)) * sstep(0.35, 0.6, fbm(h.p, 0.02, 4)));
    return { alb: mix3(c, [0.17, 0.25, 0.1], moss * 0.8), emi: EM0 };
  },
});

const themes = { dev, tech, gothic, hell, steam, egypt, ice, hive, castle };

/** The decorated map: the untouched base brushes plus this theme's kit, lights and environment. */
function decorate(base, themeId, variantId, seed) {
  const th = themes[themeId];
  if (themeId === 'dev') return { theme: th, variant: {}, brushes: base.brushes.slice(), lights: base.sem.lights, env: Object.assign({}, th.env, { sun: null }) };
  const v = th.variants[variantId || Object.keys(th.variants)[0]];
  const k = th.kit(base.sem, v, seed || 1);
  k.brushes.forEach((b, i) => { b.id = 1000 + i; });
  return { theme: th, variant: v, brushes: base.brushes.concat(k.brushes), lights: k.lights, env: th.env(v), kitCount: k.brushes.length };
}

const VXT = { themes, decorate, hash3, vnoise, fbm, sstep, clamp01, mix3, scale3, bricks };
if (typeof module !== 'undefined' && module.exports) module.exports = VXT;
else root.VXT = VXT;
})(typeof globalThis !== 'undefined' ? globalThis : this);

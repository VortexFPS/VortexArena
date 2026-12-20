// Ray-casts the mockup scenes into the pictures the HUD mockups sit on.
//
//   node render.js              every job
//   node render.js fly gothic   only jobs whose name contains one of the words
//   node render.js --draft ...  quarter resolution, no supersampling: for checking composition quickly
//
// Output goes to ../renders/<job>.jpg. Nothing here is the game's renderer: it is a small software ray
// caster whose only purpose is believable, consistent viewport imagery for a design document.
'use strict';
const fs = require('fs'), path = require('path'), os = require('os');
const { execFileSync } = require('child_process');
const VX = require('./vx-scene.js'), TH = require('./vx-themes.js');
const { dot, norm, sub, add, mul, cross } = VX;
const { hash3, vnoise, fbm, sstep, clamp01, mix3, scale3, bricks } = TH;

const OUT = path.join(__dirname, '..', 'renders');
const DRAFT = process.argv.includes('--draft');
const only = process.argv.slice(2).filter((a) => !a.startsWith('--'));

// ---------------------------------------------------------------------- acceleration
function buildBVH(brushes) {
  const items = brushes.map((b, i) => ({ i, c: [(b.min[0] + b.max[0]) / 2, (b.min[1] + b.max[1]) / 2, (b.min[2] + b.max[2]) / 2] }));
  const nodes = [];
  (function build(list) {
    const mn = [1e9, 1e9, 1e9], mx = [-1e9, -1e9, -1e9];
    for (const it of list) for (let k = 0; k < 3; k++) {
      mn[k] = Math.min(mn[k], brushes[it.i].min[k]); mx[k] = Math.max(mx[k], brushes[it.i].max[k]);
    }
    const node = { mn, mx, left: -1, right: -1, items: null };
    const idx = nodes.push(node) - 1;
    if (list.length <= 3) { node.items = list.map((it) => it.i); return idx; }
    const ext = [mx[0] - mn[0], mx[1] - mn[1], mx[2] - mn[2]];
    const ax = ext[0] > ext[1] ? (ext[0] > ext[2] ? 0 : 2) : (ext[1] > ext[2] ? 1 : 2);
    list.sort((a, b) => a.c[ax] - b.c[ax]);
    const mid = list.length >> 1;
    node.left = build(list.slice(0, mid));
    node.right = build(list.slice(mid));
    return idx;
  })(items);
  return nodes;
}
function hitBox(mn, mx, o, inv, tmax) {
  let t0 = 0, t1 = tmax;
  for (let k = 0; k < 3; k++) {
    let a = (mn[k] - o[k]) * inv[k], b = (mx[k] - o[k]) * inv[k];
    if (a > b) { const s = a; a = b; b = s; }
    if (a > t0) t0 = a;
    if (b < t1) t1 = b;
    if (t0 > t1) return false;
  }
  return true;
}
function rayBrush(b, o, d, tmax) {
  let t0 = 1e-3, t1 = tmax, pi = -1;
  const P = b.planes;
  for (let i = 0; i < P.length; i++) {
    const n = P[i].n, den = n[0] * d[0] + n[1] * d[1] + n[2] * d[2];
    const dist = n[0] * o[0] + n[1] * o[1] + n[2] * o[2] - P[i].d;
    if (den > -1e-9 && den < 1e-9) { if (dist > 0) return -1; continue; }
    const t = -dist / den;
    if (den < 0) { if (t > t0) { t0 = t; pi = i; } } else if (t < t1) t1 = t;
    if (t0 > t1) return -1;
  }
  if (pi < 0) return -1;
  rayBrush.t = t0;
  return pi;
}
/** Nearest hit, or with `any` the first thing in the way. `skip(b)` leaves brushes out. */
function trace(W, o, d, tmax, any, skip) {
  const inv = [1 / (d[0] || 1e-12), 1 / (d[1] || 1e-12), 1 / (d[2] || 1e-12)];
  const stack = [0];
  let best = null, bt = tmax;
  while (stack.length) {
    const node = W.bvh[stack.pop()];
    if (!hitBox(node.mn, node.mx, o, inv, bt)) continue;
    if (node.items) {
      for (const bi of node.items) {
        const b = W.brushes[bi];
        if (skip && skip(b)) continue;
        const pi = rayBrush(b, o, d, bt);
        if (pi >= 0) {
          bt = rayBrush.t;
          best = { t: bt, b, pi, bi };
          if (any) return best;
        }
      }
    } else { stack.push(node.left, node.right); }
  }
  return best;
}

// ---------------------------------------------------------------------- shading
function classify(n) { return n[2] > 0.985 ? 'floor' : n[2] > 0.6 ? 'slope' : n[2] < -0.7 ? 'ceil' : 'wall'; }
function fill(h) {
  const n = h.n, p = h.p;
  if (Math.abs(n[2]) > 0.6) { h.u = p[0]; h.v = p[1]; }
  else if (Math.abs(n[0]) > Math.abs(n[1])) { h.u = p[1]; h.v = p[2]; }
  else { h.u = p[0]; h.v = p[2]; }
  const onPlatform = p[0] > 704 && p[0] < 1024 && p[1] > 0 && p[1] < 768;
  h.zf = Math.max(0, p[2] - (onPlatform ? 96 : 0));
  h.cls = classify(n);
  h.role = h.b.role;
}
function basis(n) {
  const up = Math.abs(n[2]) < 0.9 ? [0, 0, 1] : [1, 0, 0];
  const u = norm(cross(up, n));
  return [u, cross(n, u)];
}
function occlusion(W, p, n, px, py, samples) {
  const [u, v] = basis(n);
  let occ = 0;
  const rot = hash3(px, py, 17) * Math.PI * 2;
  for (let i = 0; i < samples; i++) {
    const a = rot + i * 2.399963, r = Math.sqrt((i + 0.5) / samples), z = Math.sqrt(1 - r * r);
    const d = [u[0] * Math.cos(a) * r + v[0] * Math.sin(a) * r + n[0] * z, u[1] * Math.cos(a) * r + v[1] * Math.sin(a) * r + n[1] * z,
      u[2] * Math.cos(a) * r + v[2] * Math.sin(a) * r + n[2] * z];
    const hit = trace(W, [p[0] + n[0] * 0.6, p[1] + n[1] * 0.6, p[2] + n[2] * 0.6], d, 84, true, (b) => b.noShadow || b.role === 'glass');
    if (hit) occ += 1 - hit.t / 84;
  }
  return 1 - Math.min(1, occ / samples * 1.5);
}
const noShade = (b) => b.noShadow || b.role === 'glass' || b.role === 'item';

const CLASS = {
  floor: [0.24, 0.50, 0.84], wall: [0.72, 0.63, 0.47], ceil: [0.45, 0.47, 0.52], slope: [0.20, 0.72, 0.65],
  step: [0.18, 0.75, 0.44], pillar: [0.65, 0.42, 0.84], glass: [0.34, 0.78, 0.94], pad: [1.0, 0.37, 0.43],
  pedestal: [1.0, 0.76, 0.10], item: [1.0, 0.76, 0.10], crate: [0.88, 0.54, 0.23],
};

function shade(W, job, hit, o, d, px, py) {
  const b = hit.b, n = b.planes[hit.pi].n;
  const p = [o[0] + d[0] * hit.t, o[1] + d[1] * hit.t, o[2] + d[2] * hit.t];
  const h = { p, n, b, t: hit.t, ao: 1 };
  fill(h);
  const env = W.env;
  if (job.ao !== false) h.ao = occlusion(W, p, n, px, py, job.aoSamples || 5);

  if (job.style === 'interp') {
    // the interpreter's view: one flat colour per CLASS of thing, shaded just enough to read the form
    const c = CLASS[b.role !== 'struct' ? b.role : h.cls] || CLASS.wall;
    const k = (0.55 + 0.45 * Math.max(0, n[0] * 0.3 + n[1] * -0.45 + n[2] * 0.84)) * (0.55 + 0.45 * h.ao);
    return scale3(c, k * 1.15);
  }

  const m = W.theme.mat(h, W.variant);
  let L = scale3(env.ambient, 0.45 + 0.55 * h.ao);
  const ps = [p[0] + n[0] * 0.7, p[1] + n[1] * 0.7, p[2] + n[2] * 0.7];
  for (const l of W.lights) {
    const v = [l.pos[0] - p[0], l.pos[1] - p[1], l.pos[2] - p[2]];
    const dist = Math.hypot(v[0], v[1], v[2]);
    if (dist > l.radius) continue;
    const ndl = (n[0] * v[0] + n[1] * v[1] + n[2] * v[2]) / dist;
    if (ndl <= 0) continue;
    const f = 1 - (dist / l.radius) * (dist / l.radius), att = f * f;
    if (att * l.power < 0.004) continue;
    if (!l.noShadow && trace(W, ps, [v[0] / dist, v[1] / dist, v[2] / dist], dist - 2, true, noShade)) continue;
    const k = ndl * att * l.power * 2.4;
    L = [L[0] + l.color[0] * k, L[1] + l.color[1] * k, L[2] + l.color[2] * k];
  }
  if (env.sun) {
    const s = env.sun, ndl = dot(n, s.dir);
    if (ndl > 0 && !trace(W, ps, s.dir, 6000, true, noShade)) {
      let tint = [1, 1, 1];
      const g = W.glass && rayBrush(W.glass, ps, s.dir, 6000) >= 0 ? rayBrush.t : -1;
      if (g > 0) {
        const gh = { p: [ps[0] + s.dir[0] * g, ps[1] + s.dir[1] * g, ps[2] + s.dir[2] * g], n: [-1, 0, 0], b: W.glass, ao: 1 };
        fill(gh);
        const gm = W.theme.mat(gh, W.variant);
        tint = gm.tint || (gm.emi[0] + gm.emi[1] + gm.emi[2] > 0.01 ? [0.9, 0.9, 0.9] : [0.05, 0.05, 0.05]);
      }
      const k = ndl * s.power * 1.7;
      L = [L[0] + s.color[0] * tint[0] * k, L[1] + s.color[1] * tint[1] * k, L[2] + s.color[2] * tint[2] * k];
    }
  }
  let c = [m.alb[0] * L[0] + m.emi[0], m.alb[1] * L[1] + m.emi[1], m.alb[2] * L[2] + m.emi[2]];
  if (job.select && job.select(b)) c = [c[0] * 0.55 + 0.50, c[1] * 0.55 + 0.27, c[2] * 0.55 + 0.05];
  if (env.fog) {
    const f = 1 - Math.exp(-hit.t * env.fog.density);
    c = mix3(c, scale3(env.fog.color, 1.6), f);
  }
  return c;
}

// ---------------------------------------------------------------------- the block yard (voxel DDA)
const BLOCK = {
  brick(u, v) { const t = bricks(u, v, 16, 8, true); return scale3([0.56, 0.23, 0.16], t.edge < 0.9 ? 0.55 : 0.82 + 0.3 * t.id); },
  concrete(u, v, p) { return scale3([0.52, 0.53, 0.54], 0.9 + 0.16 * fbm(p, 0.12, 3)); },
  wood(u, v) { const t = bricks(u, v, 32, 8, true); return scale3([0.50, 0.33, 0.17], (t.edge < 0.7 ? 0.6 : 0.85 + 0.25 * t.id) * (0.9 + 0.2 * vnoise(u * 0.6, v * 0.06, 1))); },
  stone(u, v, p) { const t = bricks(u + 4 * vnoise(v * 0.2, 1, 1), v, 16, 11, true); const moss = sstep(0.5, 0.7, fbm(p, 0.03, 3)); return mix3(scale3([0.42, 0.43, 0.42], t.edge < 1 ? 0.5 : 0.75 + 0.4 * t.id), [0.2, 0.33, 0.13], moss * 0.8); },
  metal(u, v) { const e = Math.min(u % 32, 32 - (u % 32), v % 32, 32 - (v % 32)); const riv = Math.hypot((u % 32) - 16, (v % 32) - 16) > 12.5 && e > 2 && e < 5 ? 1.25 : 1; return scale3([0.36, 0.40, 0.46], riv * (e < 1.5 ? 0.5 : 1)); },
  glass() { return [0.55, 0.8, 0.9]; },
  lamp() { return [1.0, 0.85, 0.55]; },
};
function yardSky(d) {
  const t = clamp01(d[2] * 1.5 + 0.04);
  let c = mix3([0.92, 0.66, 0.42], [0.13, 0.27, 0.55], Math.pow(t, 0.55));
  if (d[2] > 0.02) {
    const q = [d[0] / d[2] * 0.9, d[1] / d[2] * 0.9, 3.7];
    const cl = sstep(0.5, 0.75, fbm(q, 1, 4)) * sstep(0.02, 0.2, d[2]);
    c = mix3(c, [1.0, 0.86, 0.72], cl * 0.75);
  }
  return scale3(c, 1.25);
}
function dda(Y, o, d, tmax) {
  const S = Y.size;
  let x = Math.floor(o[0] / S), y = Math.floor(o[1] / S), z = Math.floor(o[2] / S);
  const sx = d[0] > 0 ? 1 : -1, sy = d[1] > 0 ? 1 : -1, sz = d[2] > 0 ? 1 : -1;
  const dx = Math.abs(S / (d[0] || 1e-12)), dy = Math.abs(S / (d[1] || 1e-12)), dz = Math.abs(S / (d[2] || 1e-12));
  let tx = ((d[0] > 0 ? (x + 1) * S - o[0] : o[0] - x * S)) / Math.abs(d[0] || 1e-12);
  let ty = ((d[1] > 0 ? (y + 1) * S - o[1] : o[1] - y * S)) / Math.abs(d[1] || 1e-12);
  let tz = ((d[2] > 0 ? (z + 1) * S - o[2] : o[2] - z * S)) / Math.abs(d[2] || 1e-12);
  let t = 0, face = -1;
  for (let i = 0; i < 400 && t < tmax; i++) {
    const m = Y.cells.get(x + ',' + y + ',' + z);
    if (m && face >= 0) return { t, m, n: face === 0 ? [-sx, 0, 0] : face === 1 ? [0, -sy, 0] : [0, 0, -sz], cell: [x, y, z] };
    if (tx < ty && tx < tz) { t = tx; tx += dx; x += sx; face = 0; }
    else if (ty < tz) { t = ty; ty += dy; y += sy; face = 1; }
    else { t = tz; tz += dz; z += sz; face = 2; }
    if (z < 0 || z > 40) break;
  }
  return null;
}
function yardTrace(Y, o, d, tmax) {
  let hit = dda(Y, o, d, tmax);
  if (d[2] < -1e-6) {
    const t = -o[2] / d[2];
    if (t > 0 && t < tmax && (!hit || t < hit.t)) hit = { t, m: 'ground', n: [0, 0, 1] };
  }
  return hit;
}
function yardShade(Y, o, d, depth) {
  const sun = norm([0.45, -0.62, 0.52]);
  const hit = yardTrace(Y, o, d, 9000);
  if (!hit) return yardSky(d);
  const p = [o[0] + d[0] * hit.t, o[1] + d[1] * hit.t, o[2] + d[2] * hit.t], n = hit.n;
  let u, v;
  if (Math.abs(n[2]) > 0.5) { u = p[0]; v = p[1]; } else if (Math.abs(n[0]) > 0.5) { u = p[1]; v = p[2]; } else { u = p[0]; v = p[2]; }
  u = ((u % 3200) + 3200) % 3200; v = ((v % 3200) + 3200) % 3200;
  let alb, emi = [0, 0, 0];
  if (hit.m === 'ground') {
    const e = Math.min(u % 32, 32 - (u % 32), v % 32, 32 - (v % 32)), E = Math.min(u % 256, 256 - (u % 256), v % 256, 256 - (v % 256));
    alb = scale3([0.30, 0.31, 0.33], (0.92 + 0.16 * fbm(p, 0.02, 3)) * (E < 1.6 ? 1.7 : e < 0.8 ? 1.3 : 1));
  } else {
    alb = BLOCK[hit.m](u, v, p);
    const e = Math.min(u % 32, 32 - (u % 32), v % 32, 32 - (v % 32));
    if (e < 0.7 && hit.m !== 'glass') alb = scale3(alb, 0.7);
    if (hit.m === 'lamp') emi = [3.4, 2.6, 1.4];
  }
  const ps = [p[0] + n[0] * 0.5, p[1] + n[1] * 0.5, p[2] + n[2] * 0.5];
  // glass: tinted, and you see through it
  if (hit.m === 'glass' && depth < 3) {
    const behind = yardShade(Y, [p[0] + d[0] * 33, p[1] + d[1] * 33, p[2] + d[2] * 33], d, depth + 1);
    return mix3(behind, [0.5, 0.78, 0.9], 0.28);
  }
  const ndl = Math.max(0, dot(n, sun));
  const sh = ndl > 0 && yardTrace(Y, ps, sun, 4000) ? 0 : 1;
  // contact shade from neighbouring blocks: the cheap corner-darkening that sells stacked cubes
  let occ = 0;
  for (let i = 0; i < 5; i++) {
    const [bu, bv] = basis(n), a = i * 2.4 + hash3(p[0] * 7, p[1] * 7, p[2] * 7) * 6.28, r = Math.sqrt((i + 0.5) / 5), z = Math.sqrt(1 - r * r);
    const dd = [bu[0] * Math.cos(a) * r + bv[0] * Math.sin(a) * r + n[0] * z, bu[1] * Math.cos(a) * r + bv[1] * Math.sin(a) * r + n[1] * z, bu[2] * Math.cos(a) * r + bv[2] * Math.sin(a) * r + n[2] * z];
    const hh = yardTrace(Y, ps, dd, 56);
    if (hh) occ += 1 - hh.t / 56;
  }
  const ao = 1 - Math.min(1, occ / 5 * 1.4);
  const sky = scale3([0.36, 0.42, 0.55], (0.5 + 0.5 * Math.max(0, n[2])) * (0.4 + 0.6 * ao));
  let lamp = [0, 0, 0];
  for (const lp of Y.lamps) {
    const vv = sub(lp, p), dist = Math.hypot(vv[0], vv[1], vv[2]);
    if (dist < 300) { const k = Math.max(0, dot(n, vv) / dist) * Math.pow(1 - dist / 300, 2) * 1.6; lamp = add(lamp, scale3([1.0, 0.75, 0.42], k)); }
  }
  let c = [alb[0] * (sky[0] + 1.45 * ndl * sh * 1.0 + lamp[0]) + emi[0], alb[1] * (sky[1] + 1.45 * ndl * sh * 0.9 + lamp[1]) + emi[1], alb[2] * (sky[2] + 1.45 * ndl * sh * 0.74 + lamp[2]) + emi[2]];
  const f = 1 - Math.exp(-hit.t * 0.00016);
  return mix3(c, [0.80, 0.66, 0.54], f);
}

// ---------------------------------------------------------------------- image pipeline
function renderJob(job) {
  const scale = DRAFT ? 0.25 : 1, ss = DRAFT ? 1 : (job.ss || 2);
  const w = Math.round(job.w * scale), h = Math.round(job.h * scale);
  const cam = VX.camera(Object.assign({}, VX.shots[job.shot], job.cam || {}, { w, h }));
  const t0 = Date.now();
  let W = null, Y = null;
  if (job.scene === 'yard') {
    Y = VX.yard();
    Y.lamps = [];
    for (const [k, m] of Y.cells) if (m === 'lamp') { const [x, y, z] = k.split(',').map(Number); Y.lamps.push([x * 32 + 16, y * 32 + 16, z * 32 + 16]); }
  } else {
    const base = VX.arena();
    const deco = TH.decorate(base, job.theme || 'dev', job.variant, job.seed || 1);
    let brushes = deco.brushes;
    if (job.cut) brushes = brushes.filter((b) => !b.ceil && !b.near && !(b.kit && job.cutKit));
    if (job.cut) brushes = brushes.filter((b) => !(b.kit && (b.max[2] > 262 || b.max[1] < 30 || b.max[0] < 30)));
    W = { brushes, bvh: buildBVH(brushes), lights: deco.lights || base.sem.lights, env: deco.env, theme: deco.theme, variant: deco.variant };
    W.glass = brushes.find((b) => b.role === 'glass');
    if (job.cut) { W.env = Object.assign({}, W.env, { fog: null, sky: () => [0.035, 0.045, 0.065] }); }
  }

  const hdr = new Float32Array(w * h * 3);
  const ids = job.edges ? new Int32Array(w * ss * h * ss) : null;
  const o = cam.pos;
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      let r = 0, g = 0, b = 0;
      for (let sy = 0; sy < ss; sy++) for (let sx = 0; sx < ss; sx++) {
        const px = x + (sx + 0.5) / ss, py = y + (sy + 0.5) / ss;
        const d = cam.ray(px, py);
        let c;
        if (Y) c = yardShade(Y, o, d, 0);
        else {
          const hit = trace(W, o, d, 1e5, false, null);
          if (ids) ids[(y * ss + sy) * w * ss + x * ss + sx] = hit ? hit.bi * 16 + hit.pi + 1 : 0;
          c = hit ? shade(W, job, hit, o, d, x * ss + sx, y * ss + sy) : W.env.sky(d);
        }
        r += c[0]; g += c[1]; b += c[2];
      }
      const i = (y * w + x) * 3, k = 1 / (ss * ss);
      hdr[i] = r * k; hdr[i + 1] = g * k; hdr[i + 2] = b * k;
    }
  }

  // bloom: what is brighter than white bleeds a little, which is what makes a light read as a light
  if (job.bloom !== false) {
    const q = 4, bw = Math.ceil(w / q), bh = Math.ceil(h / q);
    let buf = new Float32Array(bw * bh * 3);
    for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
      const i = (y * w + x) * 3, j = ((y / q | 0) * bw + (x / q | 0)) * 3;
      for (let k = 0; k < 3; k++) buf[j + k] += Math.max(0, hdr[i + k] - 1.0) / (q * q);
    }
    const blur = (src, dx, dy, rad) => {
      const dst = new Float32Array(src.length);
      for (let y = 0; y < bh; y++) for (let x = 0; x < bw; x++) for (let k = 0; k < 3; k++) {
        let s = 0, n = 0;
        for (let t = -rad; t <= rad; t++) {
          const xx = x + dx * t, yy = y + dy * t;
          if (xx < 0 || yy < 0 || xx >= bw || yy >= bh) continue;
          s += src[(yy * bw + xx) * 3 + k]; n++;
        }
        dst[(y * bw + x) * 3 + k] = s / n;
      }
      return dst;
    };
    const rad = Math.max(2, Math.round(7 * scale));
    for (let p = 0; p < 3; p++) { buf = blur(buf, 1, 0, rad); buf = blur(buf, 0, 1, rad); }
    for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
      const fx = x / q - 0.5, fy = y / q - 0.5, x0 = Math.max(0, Math.floor(fx)), y0 = Math.max(0, Math.floor(fy));
      const x1 = Math.min(bw - 1, x0 + 1), y1 = Math.min(bh - 1, y0 + 1), ax = clamp01(fx - x0), ay = clamp01(fy - y0);
      for (let k = 0; k < 3; k++) {
        const v = (buf[(y0 * bw + x0) * 3 + k] * (1 - ax) + buf[(y0 * bw + x1) * 3 + k] * ax) * (1 - ay)
          + (buf[(y1 * bw + x0) * 3 + k] * (1 - ax) + buf[(y1 * bw + x1) * 3 + k] * ax) * ay;
        hdr[(y * w + x) * 3 + k] += v * (job.bloomGain || 1.6);
      }
    }
  }

  const out = Buffer.alloc(w * h * 3);
  const exp = job.exposure || 1.0;
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    let edge = 0;
    if (ids) {
      for (let sy = 0; sy < ss; sy++) for (let sx = 0; sx < ss; sx++) {
        const X = x * ss + sx, Yy = y * ss + sy, id = ids[Yy * w * ss + X];
        if ((X + 1 < w * ss && ids[Yy * w * ss + X + 1] !== id) || (Yy + 1 < h * ss && ids[(Yy + 1) * w * ss + X] !== id)) edge++;
      }
      edge /= ss * ss;
    }
    const i = (y * w + x) * 3;
    for (let k = 0; k < 3; k++) {
      let c = hdr[i + k] * exp;
      c = c * (1 + c * 0.12) / (1 + c);                    // soft shoulder
      c = Math.pow(clamp01(c), 1 / 2.2);
      if (edge) c = c * (1 - edge * (job.edgeDark || 0.55)) + (job.edgeLight || 0) * edge;
      out[i + k] = Math.round(clamp01(c) * 255);
    }
  }
  fs.mkdirSync(OUT, { recursive: true });
  const ppm = path.join(os.tmpdir(), `vxmock-${job.name}.ppm`);
  fs.writeFileSync(ppm, Buffer.concat([Buffer.from(`P6\n${w} ${h}\n255\n`), out]));
  const dst = path.join(OUT, job.name + (DRAFT ? '.draft' : '') + '.jpg');
  execFileSync('convert', [ppm, '-quality', String(job.quality || 90), dst]);
  fs.unlinkSync(ppm);
  console.log(`${job.name}  ${w}x${h} ss${ss}  ${((Date.now() - t0) / 1000).toFixed(1)}s`);
}

// ---------------------------------------------------------------------- jobs
const jobs = [];
const selPillar = (b) => b.role === 'pillar' && b.min[0] === 480 && b.min[1] === 560;
// the editor's own view of the map: greybox, lit preview, brush seams drawn
jobs.push({ name: 'fly-dev', shot: 'fly', w: 1600, h: 900, theme: 'dev', edges: true, select: selPillar, exposure: 1.25 });
jobs.push({ name: 'fly-dev-plain', shot: 'fly', w: 1600, h: 900, theme: 'dev', edges: true, exposure: 1.25 });
jobs.push({ name: 'radiant-cam', shot: 'radiantCam', w: 800, h: 450, theme: 'dev', edges: true, select: selPillar, exposure: 1.25 });
jobs.push({ name: 'yard', scene: 'yard', shot: 'yard', w: 1600, h: 900, exposure: 0.9 });
// the interpreter's dollhouse: ceilings and the two near walls lifted off
jobs.push({ name: 'doll-interp', shot: 'doll', w: 1600, h: 900, theme: 'dev', style: 'interp', cut: true, cutKit: true, edges: true, edgeDark: 0.7, bloom: false });
jobs.push({ name: 'doll-gothic', shot: 'doll', w: 1600, h: 900, theme: 'gothic', variant: 'sanctified', cut: true, exposure: 1.5 });
// hero shots through the fly camera
const hero = [['tech', 'installation'], ['gothic', 'sanctified'], ['hell', 'brimstone'], ['steam', 'brassworks']];
for (const [t, v] of hero) jobs.push({ name: `fly-${t}`, shot: 'fly', w: 1600, h: 900, theme: t, variant: v, exposure: 1.35 });
// gallery cards: every theme, and every variant of the four full ones
for (const t of ['tech', 'gothic', 'hell', 'steam'])
  for (const v of Object.keys(TH.themes[t].variants)) jobs.push({ name: `card-${t}-${v}`, shot: 'fly', w: 640, h: 360, theme: t, variant: v, exposure: 1.35 });
for (const t of ['egypt', 'ice', 'hive', 'castle']) jobs.push({ name: `card-${t}-base`, shot: 'fly', w: 640, h: 360, theme: t, variant: 'base', exposure: 1.35 });
jobs.push({ name: 'card-dev', shot: 'fly', w: 640, h: 360, theme: 'dev', edges: true, exposure: 1.25 });
// the same variant, three seeds: what "reroll" changes
for (const s of [2, 3, 4]) jobs.push({ name: `seed-gothic-${s}`, shot: 'fly', w: 640, h: 360, theme: 'gothic', variant: 'sanctified', seed: s, exposure: 1.35 });

for (const job of jobs) {
  if (only.length && !only.some((o) => job.name.includes(o))) continue;
  renderJob(job);
}

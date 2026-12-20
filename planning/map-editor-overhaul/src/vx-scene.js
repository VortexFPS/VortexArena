// Mockup scene kit for the map-editor overhaul plan.
//
// One small arena ("the hall") and one block-built yard, described as convex brushes (plane sets, exactly
// how a .vmap stores them), plus a pinhole camera. The same file runs in two places:
//   * Node (render.js) ray-casts the scenes into the viewport pictures the mockups sit on;
//   * the browser (the mockup pages) uses the same camera to project selection outlines, gizmos, ghost
//     blocks and labels on top of those pictures, so overlays line up with the pixels by construction.
//
// Units are Quake units, Z up, exactly like the editor's HUD readouts.
(function (root) {
  'use strict';

  // ------------------------------------------------------------------ vectors
  const add = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
  const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
  const mul = (a, s) => [a[0] * s, a[1] * s, a[2] * s];
  const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
  const len = (a) => Math.hypot(a[0], a[1], a[2]);
  const norm = (a) => { const l = len(a) || 1; return [a[0] / l, a[1] / l, a[2] / l]; };

  // ------------------------------------------------------------------ brushes
  // A brush is the intersection of half-spaces n.p <= d. `role` says what the thing is; a 'struct' brush is
  // classified per face by its normal (floor / wall / ceiling / slope), which is what the interpreter does.
  function box(min, max, props) {
    const b = Object.assign({ role: 'struct' }, props || {});
    b.min = min.slice(); b.max = max.slice();
    b.planes = [
      { n: [1, 0, 0], d: max[0] }, { n: [-1, 0, 0], d: -min[0] },
      { n: [0, 1, 0], d: max[1] }, { n: [0, -1, 0], d: -min[1] },
      { n: [0, 0, 1], d: max[2] }, { n: [0, 0, -1], d: -min[2] },
    ];
    return b;
  }

  /** Cut a brush with one more plane (keeps the side n.p <= n.point), then refit its bounds. */
  function clip(b, n, point) {
    n = norm(n);
    b.planes.push({ n, d: dot(n, point) });
    refit(b);
    return b;
  }

  /** An n-sided column around an axis ('z' upright, 'x' or 'y' lying down). */
  function prism(center, radius, half, sides, axis, props) {
    const c = center, ax = axis || 'z';
    const ext = ax === 'z' ? [radius, radius, half] : ax === 'x' ? [half, radius, radius] : [radius, half, radius];
    const b = box(sub(c, ext), add(c, ext), props);
    for (let i = 0; i < sides; i++) {
      const a = (i + 0.5) / sides * Math.PI * 2, ca = Math.cos(a), sa = Math.sin(a);
      const n = ax === 'z' ? [ca, sa, 0] : ax === 'x' ? [0, ca, sa] : [ca, 0, sa];
      b.planes.push({ n, d: dot(n, c) + radius * Math.cos(Math.PI / sides) });
    }
    refit(b);
    return b;
  }

  /** A four-sided spike: base rectangle, apex above (or below with a negative height). */
  function spike(base, size, height, props) {
    const h = Math.abs(height), up = height > 0;
    const z0 = up ? base[2] : base[2] - h, z1 = up ? base[2] + h : base[2];
    const b = box([base[0] - size, base[1] - size, z0], [base[0] + size, base[1] + size, z1], props);
    const apex = [base[0], base[1], up ? z1 : z0];
    const s = up ? 1 : -1;
    for (const [nx, ny] of [[1, 0], [-1, 0], [0, 1], [0, -1]])
      b.planes.push({ n: norm([nx * h, ny * h, s * size]), d: dot(norm([nx * h, ny * h, s * size]), apex) });
    refit(b);
    return b;
  }

  function clipPoly(pts, n, d) {
    const out = [];
    for (let i = 0; i < pts.length; i++) {
      const a = pts[i], b = pts[(i + 1) % pts.length];
      const da = dot(n, a) - d, db = dot(n, b) - d;
      if (da <= 1e-4) out.push(a);
      if ((da < -1e-4 && db > 1e-4) || (da > 1e-4 && db < -1e-4)) {
        const t = da / (da - db);
        out.push(add(a, mul(sub(b, a), t)));
      }
    }
    return out;
  }

  /** The face polygons of a brush: each plane's big quad clipped by every other plane. */
  function windings(b) {
    const res = [];
    for (let i = 0; i < b.planes.length; i++) {
      const { n, d } = b.planes[i];
      const up = Math.abs(n[2]) < 0.9 ? [0, 0, 1] : [1, 0, 0];
      const u = norm(cross(up, n)), v = cross(n, u), o = mul(n, d), S = 1e5;
      let pts = [add(o, add(mul(u, -S), mul(v, -S))), add(o, add(mul(u, S), mul(v, -S))),
                 add(o, add(mul(u, S), mul(v, S))), add(o, add(mul(u, -S), mul(v, S)))];
      for (let j = 0; j < b.planes.length && pts.length; j++)
        if (j !== i) pts = clipPoly(pts, b.planes[j].n, b.planes[j].d);
      if (pts.length >= 3) res.push({ plane: i, n, pts });
    }
    return res;
  }

  function refit(b) {
    const mn = [1e9, 1e9, 1e9], mx = [-1e9, -1e9, -1e9];
    for (const w of windings(b)) for (const p of w.pts) for (let k = 0; k < 3; k++) {
      if (p[k] < mn[k]) mn[k] = p[k];
      if (p[k] > mx[k]) mx[k] = p[k];
    }
    b.min = mn; b.max = mx;
  }

  // ------------------------------------------------------------------ camera
  // yaw 0 looks along +X and turns towards +Y; pitch is positive looking up; fov is horizontal, in degrees.
  function camera(c) {
    const y = c.yaw * Math.PI / 180, p = c.pitch * Math.PI / 180;
    const f = [Math.cos(p) * Math.cos(y), Math.cos(p) * Math.sin(y), Math.sin(p)];
    const r = norm([Math.sin(y), -Math.cos(y), 0]);
    const u = cross(r, f);
    const t = Math.tan((c.fov || 100) * Math.PI / 360), aspect = c.h / c.w;
    const cam = Object.assign({}, c, { f, r, u, t, aspect });
    cam.ray = (px, py) => {
      const x = (2 * px / c.w - 1) * t, yy = (1 - 2 * py / c.h) * t * aspect;
      return norm([f[0] + r[0] * x + u[0] * yy, f[1] + r[1] * x + u[1] * yy, f[2] + r[2] * x + u[2] * yy]);
    };
    cam.project = (pt) => {
      const v = sub(pt, c.pos), z = dot(v, f);
      if (z < 1) return null;
      return [(dot(v, r) / (z * t) + 1) / 2 * c.w, (1 - dot(v, u) / (z * t * aspect)) / 2 * c.h, z];
    };
    return cam;
  }

  // ------------------------------------------------------------------ the hall
  // A hall with four pillars, a raised platform reached by stairs and a ramp, a doorway into a corridor that
  // turns into a side room, and a high window. Small enough to read at a glance, rich enough that the
  // interpreter has rooms, a portal graph, pillars, stairs, a slope, a window and gameplay entities to find.
  function arena() {
    const B = [];
    const put = (b) => { b.id = B.length + 1; B.push(b); return b; };
    const PX = [224, 512], PY = [176, 592];                 // the colonnade: two rows of two

    // hall shell
    put(box([-32, -32, -32], [1056, 800, 0], { name: 'hall floor', space: 'hall' }));
    put(box([-32, -32, 320], [1056, 800, 352], { name: 'hall ceiling', space: 'hall', ceil: true }));
    put(box([-32, -32, 0], [1056, 0, 320], { name: 'south wall', space: 'hall', near: true }));
    put(box([-32, 0, 0], [0, 768, 320], { name: 'west wall', space: 'hall', near: true }));
    put(box([-32, 768, 0], [416, 800, 320], { name: 'north wall a', space: 'hall' }));
    put(box([544, 768, 0], [1056, 800, 320], { name: 'north wall b', space: 'hall' }));
    put(box([416, 768, 160], [544, 800, 320], { name: 'door lintel', space: 'hall' }));
    put(box([1024, 0, 0], [1056, 768, 176], { name: 'east wall low', space: 'hall' }));
    put(box([1024, 0, 288], [1056, 768, 320], { name: 'east wall high', space: 'hall' }));
    put(box([1024, 0, 176], [1056, 288, 288], { name: 'east wall s', space: 'hall' }));
    put(box([1024, 480, 176], [1056, 768, 288], { name: 'east wall n', space: 'hall' }));
    put(box([1038, 288, 176], [1042, 480, 288], { name: 'window', role: 'glass', space: 'hall' }));

    // platform, stairs, ramp
    put(box([704, 0, 0], [1024, 768, 96], { name: 'platform', space: 'hall' }));
    for (let i = 0; i < 4; i++)
      put(box([576 + 32 * i, 304, 24 * i], [704, 464, 24 * (i + 1)], { name: 'step ' + (i + 1), role: 'step', space: 'hall' }));
    put(clip(box([544, 592, 0], [704, 752, 96], { name: 'ramp', space: 'hall' }), [-96, 0, 160], [544, 592, 0]));

    // pillars
    for (const x of PX) for (const y of PY)
      put(box([x - 32, y - 32, 0], [x + 32, y + 32, 320], { name: 'pillar', role: 'pillar', space: 'hall' }));

    // gameplay furniture
    put(box([320, 80, 0], [400, 160, 6], { name: 'jump pad', role: 'pad', space: 'hall' }));
    put(box([844, 364, 96], [884, 404, 102], { name: 'item pedestal', role: 'pedestal', space: 'hall' }));
    put(prism([864, 384, 136], 14, 14, 8, 'z', { name: 'mega health', role: 'item', space: 'hall' }));

    // corridor (north of the hall door), then a side room east of it
    put(box([352, 800, -32], [608, 1184, 0], { name: 'corridor floor', space: 'corridor' }));
    put(box([352, 800, 192], [608, 1184, 224], { name: 'corridor ceiling', space: 'corridor', ceil: true }));
    put(box([352, 800, 0], [384, 1184, 192], { name: 'corridor west', space: 'corridor' }));
    put(box([352, 1152, 0], [1088, 1184, 256], { name: 'north end wall', space: 'corridor' }));
    put(box([576, 800, 0], [608, 960, 192], { name: 'corridor east a', space: 'corridor' }));
    put(box([576, 1088, 0], [608, 1152, 192], { name: 'corridor east b', space: 'corridor' }));
    put(box([576, 960, 144], [608, 1088, 256], { name: 'side door lintel', space: 'corridor' }));

    put(box([608, 864, -32], [1088, 1184, 0], { name: 'side floor', space: 'side' }));
    put(box([608, 864, 256], [1088, 1184, 288], { name: 'side ceiling', space: 'side', ceil: true }));
    put(box([608, 864, 0], [1088, 896, 256], { name: 'side south', space: 'side' }));
    put(box([1056, 896, 0], [1088, 1152, 256], { name: 'side east', space: 'side' }));
    put(box([576, 800, 192], [608, 960, 256], { name: 'side west hi a', space: 'side' }));
    put(box([576, 1088, 192], [608, 1152, 256], { name: 'side west hi b', space: 'side' }));
    put(box([800, 992, 0], [864, 1056, 48], { name: 'crate', role: 'crate', space: 'side' }));

    // What the interpreter would report for this map. The mockups label and colour from this, and the
    // theme kits (vx-themes.js) dress the map from it — never from the raw brush list.
    const sem = {
      spaces: [
        { id: 'hall', kind: 'Hall', min: [0, 0, 0], max: [1024, 768, 320], label: [352, 384, 0] },
        { id: 'corridor', kind: 'Corridor', min: [384, 800, 0], max: [576, 1152, 192], label: [480, 976, 0] },
        { id: 'side', kind: 'Room', min: [608, 896, 0], max: [1056, 1152, 256], label: [832, 1024, 0] },
      ],
      // interior wall runs: a -> b along the wall, n points into the room, z0 is the floor it stands on
      walls: [
        { a: [0, 768], b: [416, 768], n: [0, -1], z0: 0, z1: 320, space: 'hall' },
        { a: [544, 768], b: [704, 768], n: [0, -1], z0: 0, z1: 320, space: 'hall' },
        { a: [704, 768], b: [1024, 768], n: [0, -1], z0: 96, z1: 320, space: 'hall' },
        { a: [1024, 768], b: [1024, 0], n: [-1, 0], z0: 96, z1: 320, space: 'hall' },
        { a: [1024, 0], b: [704, 0], n: [0, 1], z0: 96, z1: 320, space: 'hall' },
        { a: [704, 0], b: [0, 0], n: [0, 1], z0: 0, z1: 320, space: 'hall' },
        { a: [0, 0], b: [0, 768], n: [1, 0], z0: 0, z1: 320, space: 'hall' },
        { a: [384, 800], b: [384, 1152], n: [1, 0], z0: 0, z1: 192, space: 'corridor' },
        { a: [384, 1152], b: [576, 1152], n: [0, -1], z0: 0, z1: 192, space: 'corridor' },
        { a: [608, 1152], b: [1056, 1152], n: [0, -1], z0: 0, z1: 256, space: 'side' },
        { a: [1056, 1152], b: [1056, 896], n: [-1, 0], z0: 0, z1: 256, space: 'side' },
        { a: [1056, 896], b: [608, 896], n: [0, 1], z0: 0, z1: 256, space: 'side' },
      ],
      pillars: [].concat(...PX.map((x) => PY.map((y) => ({ c: [x, y], w: 64, z0: 0, z1: 320 })))),
      doors: [
        { c: [480, 768], along: [1, 0], n: [0, -1], w: 128, h: 160, thick: 32, from: 'hall', to: 'corridor' },
        { c: [576, 1024], along: [0, 1], n: [-1, 0], w: 128, h: 144, thick: 32, from: 'corridor', to: 'side' },
      ],
      windows: [{ c: [1024, 384], along: [0, 1], n: [-1, 0], w: 192, z0: 176, z1: 288 }],
      platformEdge: { x: 704, y0: 0, y1: 768, z: 96 },
      lights: [
        { pos: [352, 384, 280], color: [1, 0.97, 0.92], radius: 620, power: 1.0 },
        { pos: [864, 384, 290], color: [1, 0.97, 0.92], radius: 520, power: 0.9 },
        { pos: [480, 976, 160], color: [1, 0.95, 0.88], radius: 380, power: 0.9 },
        { pos: [832, 1024, 220], color: [1, 0.97, 0.92], radius: 420, power: 0.9 },
      ],
      sun: { dir: norm([0.78, -0.12, 0.42]), color: [1.0, 0.93, 0.8], power: 1.6 },
    };
    return { brushes: B, sem };
  }

  // ------------------------------------------------------------------ the block yard
  // A build in progress on a flat yard, made of 32-unit blocks: a gatehouse with a stair, a tower stub, a
  // glass window run and lamps. Stored as a sparse cell map, which is how the block layer is specified.
  function yard() {
    const cells = new Map();
    const key = (x, y, z) => x + ',' + y + ',' + z;
    const set = (x, y, z, m) => cells.set(key(x, y, z), m);
    const fill = (x0, y0, z0, x1, y1, z1, m) => {
      for (let x = x0; x <= x1; x++) for (let y = y0; y <= y1; y++) for (let z = z0; z <= z1; z++) set(x, y, z, m);
    };
    const cut = (x0, y0, z0, x1, y1, z1) => {
      for (let x = x0; x <= x1; x++) for (let y = y0; y <= y1; y++) for (let z = z0; z <= z1; z++) cells.delete(key(x, y, z));
    };
    // gatehouse walls
    fill(8, 10, 0, 8, 22, 4, 'brick');
    fill(8, 22, 0, 20, 22, 4, 'brick');
    fill(20, 14, 0, 20, 22, 2, 'brick');
    cut(8, 15, 0, 8, 17, 2);                      // gate
    fill(8, 14, 3, 8, 18, 3, 'concrete');         // lintel course
    fill(12, 22, 2, 16, 22, 3, 'glass');          // window run
    fill(8, 10, 5, 8, 22, 5, 'concrete');         // parapet
    for (let y = 10; y <= 22; y += 2) set(8, y, 6, 'concrete');
    // tower stub
    fill(18, 20, 0, 21, 23, 7, 'stone');
    cut(19, 21, 0, 20, 22, 7);
    set(18, 20, 8, 'lamp'); set(21, 23, 8, 'lamp');
    // floor inside and a walkway
    fill(9, 11, 0, 19, 21, 0, 'wood');
    fill(9, 16, 1, 9, 16, 1, 'lamp');
    // stair up to the parapet (whole blocks; the slab/stairs shapes are shown in the palette)
    for (let i = 0; i < 3; i++) fill(10 + i, 11, 0, 10 + i, 12, i, 'concrete');
    fill(13, 11, 0, 15, 13, 2, 'concrete');
    // metal beams
    fill(9, 19, 4, 19, 19, 4, 'metal');
    fill(9, 15, 4, 19, 15, 4, 'metal');
    set(14, 19, 3, 'lamp');
    // a plinth course round the tower, and a few loose blocks where the builder last stood
    fill(17, 19, 0, 17, 23, 0, 'stone');
    set(12, 8, 0, 'wood'); set(13, 8, 0, 'stone'); set(13, 8, 1, 'metal'); set(11, 7, 0, 'brick');
    return { cells, size: 32, ground: { min: [-256, -256], max: [1280, 1280] } };
  }

  // The camera each mockup looks through. Kept here so the renderer and the pages cannot disagree.
  const shots = {
    fly: { pos: [40, 300, 132], yaw: 11, pitch: -5, fov: 98 },
    radiantCam: { pos: [30, 250, 176], yaw: 13, pitch: -11, fov: 92 },
    doll: { pos: [-400, -520, 1290], yaw: 50, pitch: -42, fov: 62 },
    yard: { pos: [452, 70, 176], yaw: 99, pitch: -8, fov: 92 },
  };

  const VX = { add, sub, mul, dot, cross, len, norm, box, clip, prism, spike, windings, refit, camera, arena, yard, shots };
  if (typeof module !== 'undefined' && module.exports) module.exports = VX;
  else root.VX = VX;
})(typeof globalThis !== 'undefined' ? globalThis : this);

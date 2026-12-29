/*
 * Generates the Vortex Arena logo/icon variations in this folder.
 *
 *   node planning/logo-variations/generate.mjs [path-to-VortexBranding]
 *
 * Every blade is drawn by VortexBranding's own Brand Studio generator (js/iconGen.js, loaded through
 * tools/rebrand/lib/studio.mjs), not redrawn here, so a chosen variation can be adopted by changing
 * parameters in spec/brand.json. VortexBranding is only read, never written.
 */
import { mkdirSync, writeFileSync, existsSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const BRAND = [process.argv[2], process.env.VORTEX_BRANDING, join(HERE, '../../../VortexBranding')].filter(Boolean).map(p => resolve(p)).find(existsSync);
if (!BRAND) throw new Error('VortexBranding not found: pass its path as the first argument or set VORTEX_BRANDING');
const lib = f => import(pathToFileURL(join(BRAND, 'tools/rebrand/lib', f)));
const { loadStudio, loadSpec } = await lib('studio.mjs');
export const { renderPng, encodeIco } = await lib('raster.mjs');
export const studio = loadStudio();
export const spec = loadSpec(join(BRAND, 'tools/rebrand/spec/brand.json')).state.icon;

/*
 * The heavy-blade family. The shipped mark cuts each blade with an unrelated circle, which leaves a big
 * hollow. Here the cut circle is the NEXT blade's outer circle grown by `gap`, so the blades fill
 * everything except an even channel. All lengths are fractions of the emblem radius.
 *   n blades · R curve radius (small = curlier) · core hollow radius · gap channel width
 *   open: degrees the channel widens toward the rim · cut/cutA: straight trim distance / angle
 */
const heavy = ({ n = 5, R = 1.05, core = 0.3, gap = 0.1, open = 0, cut = 0.8601, cutA = -3.76 } = {}) => ({
  blades: n, luneRadA: R, luneDistA: R + gap - core, luneRadB: R + gap, luneDistB: R + gap - core,
  luneAngB: spec.luneAngA + 360 / n - open, luneCutC: -cut, luneCutA: cutA, luneRoundInner: 0
});
const flat = c => ({ colorMode: 'solid', colorA: c, sheenOn: false, shadowOn: false });
const BLUE = { colorA: '#27a5fb', colorB: '#1583cb' };
const SMALL = { ...flat('#2aa9ff') };          // no gradient, sheen or shadow survives 32 px
const DARK = { bgShape: 'rounded', bgRadius: 0.22, bgMode: 'linear', bgA: '#151a21', bgB: '#0b0f14', bgAngle: 135 };
const BLUEPLATE = { ...DARK, bgA: '#1f9bf0', bgB: '#0a62a8', bgAngle: 90 };

/* One layer of blades as bare markup. All layers share the first layer's centring. */
const inner = svg => svg.replace(/^<svg[^>]*>/, '').replace(/<\/svg>$/, '');
function centring(p) {
  const m = studio.IconGen.generate(p, { backdrop: false }).match(/translate\(-256 -256\) translate\(([-\d.]+) ([-\d.]+)\)/);
  return m ? [+m[1], +m[2]] : [0, 0];
}

/* v: {plate, pad, layers:[params], under, over, clip} -> SVG text */
function compose(v, withPlate = true) {
  studio.resetUid();
  const ps = v.layers.map(l => typeof l === 'string' ? l : studio.vbMerge(spec, l));   // a string is raw markup
  const [ox, oy] = centring(ps.find(p => typeof p !== 'string'));
  studio.resetUid();
  const s = withPlate ? (1 - v.pad) : (v.emblemScale ?? 1);
  const blades = ps.map(p => typeof p === 'string' ? p : inner(studio.IconGen.generate(p, { backdrop: false, centre: 'rotation' }))).join('');
  const plate = withPlate && v.plate
    ? inner(studio.IconGen.generate(studio.vbMerge(spec, { ...v.plate }), { emblem: false })) : '';
  const art = `<g transform="translate(256 256) scale(${+s.toFixed(4)}) translate(${ox - 256} ${oy - 256})">` +
    `${v.under || ''}${blades}${v.over || ''}</g>`;
  const clipped = withPlate && v.clip
    ? `<clipPath id="plate"><rect width="512" height="512" rx="112.64"/></clipPath><g clip-path="url(#plate)">${art}</g>` : art;
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512">${plate}${clipped}</svg>`;
}

/* Shorthand for a one-layer mark with a separate small-size cut. */
const mark = (geo, small, look = {}, o = {}) => ({
  big: { plate: DARK, pad: 0.1, layers: [{ ...BLUE, ...heavy(geo), ...look }], ...o },
  small: { plate: DARK, pad: 0.05, layers: [{ ...heavy({ ...geo, ...small }), ...look, ...SMALL, ...(o.smallLook || {}) }], ...o, ...(o.smallOpts || {}) }
});
const disc = (r, fill) => `<circle cx="256" cy="256" r="${r}" fill="${fill}"/>`;

/* Straight-edged iris: each blade is a polygon between two chords, so the channels are ruler-straight. */
function iris(n, coreR, gap, fill, rot = -90) {
  const P = (r, a) => [r * Math.cos(a), r * Math.sin(a)], T = 2 * Math.PI / n, a0 = rot * Math.PI / 180;
  const core = i => P(coreR, a0 + i * T), out = i => P(250, a0 + i * T);
  const lerpHit = (a, b, c, d) => {            // intersection of lines ab and cd
    const r = [b[0] - a[0], b[1] - a[1]], s = [d[0] - c[0], d[1] - c[1]];
    const t = ((c[0] - a[0]) * s[1] - (c[1] - a[1]) * s[0]) / (r[0] * s[1] - r[1] * s[0]);
    return [a[0] + t * r[0], a[1] + t * r[1]];
  };
  const shift = (a, b, d) => { const l = Math.hypot(b[0] - a[0], b[1] - a[1]), nx = -(b[1] - a[1]) / l * d, ny = (b[0] - a[0]) / l * d; return [[a[0] + nx, a[1] + ny], [b[0] + nx, b[1] + ny]]; };
  let s = '';
  for (let i = 0; i < n; i++) {
    /* channel i runs along the core edge i->i+1 and on to the rim; the blade sits between channels i and i+1 */
    const [a, b] = shift(core(i), core(i + 1), gap / 2), [c, d] = shift(core(i + 1), core(i + 2), -gap / 2);
    const inA = lerpHit(a, b, c, d);
    const rimEdge = k => [out(k), out(k + 1)];
    /* walk to the rim polygon */
    const hit = (p, q) => { let best = null, bt = 1e9; for (let k = 0; k < n; k++) { const [u, v] = rimEdge(k), h = lerpHit(p, q, u, v);
      const t = ((h[0] - p[0]) * (q[0] - p[0]) + (h[1] - p[1]) * (q[1] - p[1])), on = (h[0] - u[0]) * (h[0] - v[0]) + (h[1] - u[1]) * (h[1] - v[1]) <= 1e-6;
      if (on && t > 0 && t < bt) { bt = t; best = [h, k]; } } return best; };
    const [h1, k1] = hit(a, b), [h2, k2] = hit(c, d);
    const pts = [inA, h1]; for (let k = k1; k !== k2; k = (k + 1) % n) pts.push(out(k + 1)); pts.push(h2);
    s += `<polygon points="${pts.map(p => `${(256 + p[0]).toFixed(2)},${(256 + p[1]).toFixed(2)}`).join(' ')}" fill="${fill}"/>`;
  }
  return s;
}
/* Bold V with the wordmark's clipped corners. */
const vee = (s, fill, key, kw) => {
  const p = [[-1, -.86], [-.42, -.86], [0, .22], [.42, -.86], [1, -.86], [.3, .8], [.2, .9], [-.2, .9], [-.3, .8]]
    .map(([x, y]) => `${(256 + x * s).toFixed(1)},${(256 + y * s).toFixed(1)}`).join(' ');
  return `<polygon points="${p}" fill="${fill}" stroke="${key}" stroke-width="${kw}" stroke-linejoin="round" paint-order="stroke"/>`;
};
const invisible = { ...flat('#000000'), blades: 5, outerR: 0.001 };
const G = { R: 1.05, core: 0.3, gap: 0.1 };

export const VARIANTS = [
  ['V01', 'Bold', 'Closest to today: same five curved blades and open core, each blade much thicker.',
    mark({ R: 0.92, core: 0.4, gap: 0.09, open: 7 }, { gap: 0.13, open: 5, core: 0.38 })],
  ['V02', 'Extra Bold', 'Blades fill the pentagon; even channels and a medium core.',
    mark(G, { gap: 0.15, core: 0.32 })],
  ['V03', 'Black', 'Maximum weight: tiny core, thin channels.',
    mark({ R: 1.05, core: 0.18, gap: 0.085 }, { gap: 0.14, core: 0.2 })],
  ['V04', 'Soft Bold', 'Extra Bold with every corner rounded; friendlier, moulded look.',
    mark({ ...G, gap: 0.11 }, { gap: 0.15 }, { luneRoundTip: 0.16, luneRoundOuter: 0.17, luneRoundInner: 0.17 })],
  ['V05', 'Blunt', "Today's sweep, with the needle-thin inner points cut short so nothing fades out.",
    mark({ R: 0.92, core: 0.42, gap: 0.13, open: 4 }, { gap: 0.17, open: 2 }, { luneRoundTip: 0.24, luneRoundInner: 0.06 })],
  ['V06', 'Quad', 'Four heavy blades, a nod to the original four-blade reference mark.',
    mark({ n: 4, R: 0.95, core: 0.27, gap: 0.11 }, { gap: 0.16 })],
  ['V07', 'Tri', 'Three huge blades; the fewest, largest shapes, so the clearest at 16 px.',
    mark({ n: 3, R: 0.85, core: 0.25, gap: 0.12 }, { gap: 0.17 })],
  ['V08', 'Aperture', 'Round outer edge instead of the pentagon; reads as a camera iris or turbine.',
    mark({ R: 0.85, core: 0.3, gap: 0.1, cut: 1.2 }, { gap: 0.15 })],
  ['V09', 'Straight Iris', 'All straight cuts, no curves; angular and mechanical like the wordmark.', {
    big: { plate: DARK, pad: 0.1, layers: [invisible], under: iris(5, 82, 26, '#27a5fb') },
    small: { plate: DARK, pad: 0.05, layers: [invisible], under: iris(5, 82, 38, '#2aa9ff') } }],
  ['V10', 'Sawblade', 'Steep trims leave a hooked tooth on every blade; the most aggressive silhouette.',
    mark({ R: 1.05, core: 0.27, gap: 0.09, cut: 0.76, cutA: -32 }, { gap: 0.13 })],
  ['V11', 'Lit Core', 'Extra Bold with a bright solid core, so the hollow centre becomes a focal point.',
    mark({ ...G, core: 0.4 }, { gap: 0.15, core: 0.44 }, {}, { over: disc(58, '#d9f4ff'), smallOpts: { over: disc(60, '#e6f8ff') } })],
  ['V12', 'Frost on Blue', 'White blades on a Vortex Blue tile; the brightest in a dark taskbar.',
    mark(G, { gap: 0.2, core: 0.36 }, flat('#f6fafd'), { plate: BLUEPLATE, smallLook: flat('#ffffff') })],
  ['V13', 'Dark on Blue', 'Inverted: near-black blades on a blue tile, so the channels glow blue.',
    { ...mark({ ...G, gap: 0.12 }, { gap: 0.22, core: 0.36 }, flat('#0b1118'), { plate: { ...BLUEPLATE, bgA: '#35b0ff', bgB: '#1283d8' }, smallLook: flat('#0b1118') }), emblemLook: BLUE }],
  ['V14', 'Full Bleed', 'Blades run off the tile edges; the whole tile is the vortex.',
    mark({ R: 0.85, core: 0.22, gap: 0.075, cut: 1.2 }, { gap: 0.11 }, { shadowOn: false, sheenOn: false }, { pad: -0.46, clip: true, emblemScale: 1 })],
  ['V15', 'Faceted', 'Each blade split into a light and a dark face; looks machined, still two flat colours.', {
    big: { plate: DARK, pad: 0.1, layers: [{ ...heavy(G), ...flat('#46b9ff') }, { ...heavy(G), ...flat('#1173b8'), luneRadB: 1.35, luneDistB: 0.85 }] },
    small: { plate: DARK, pad: 0.05, layers: [{ ...heavy({ ...G, gap: 0.15 }), ...flat('#3db4ff') }, { ...heavy({ ...G, gap: 0.15 }), ...flat('#1b8ade'), luneRadB: 1.4, luneDistB: 0.9 }] } }],
  ['V16', 'Ion', 'Extra Bold with a cyan-white to blue sweep along each blade.',
    mark(G, { gap: 0.15 }, { colorMode: 'along', colorA: '#b8f1ff', colorB: '#1487e0', gradStop: 0.42, gradSoft: 0.85 },
      { smallLook: { colorMode: 'along', colorA: '#c8f5ff', colorB: '#1c93ee' } })],
  ['V17', 'Hot Blade', 'Four blue blades and one Alert Orange blade; gives the spin a direction.',
    mark(G, { gap: 0.15 }, { colorMode: 'palette', palette: ['#1f9ff5', '#1f9ff5', '#1f9ff5', '#ff5a3c', '#1f9ff5'] },
      { smallLook: { colorMode: 'palette' } })],
  ['V18', 'Sticker', 'No tile: heavy blades on their own dark die-cut shape with a white edge.', {
    big: { pad: 0.14, emblemScale: 0.86, layers: [{ ...heavy(G), ...flat('#ffffff'), strokeOn: true, strokeW: 72, strokeColor: '#ffffff' }, disc(110, '#0d1218'),
      { ...heavy(G), ...flat('#0d1218'), strokeOn: true, strokeW: 44, strokeColor: '#0d1218' }, { ...BLUE, ...heavy(G), shadowOn: false }] },
    /* The white edge is under a pixel here and turns to grey fringe, so the small cut drops it. */
    small: { pad: 0.1, layers: [disc(110, '#0d1218'), { ...heavy(G), ...flat('#0d1218'), strokeOn: true, strokeW: 52, strokeColor: '#0d1218' },
      { ...heavy({ ...G, gap: 0.15 }), ...SMALL }] } }],
  ['V19', 'V Badge', 'A large white V for Vortex over the heavy blades; the only one with a letter.',
    mark({ R: 0.85, core: 0.3, gap: 0.08, cut: 1.2 }, { gap: 0.1 }, { colorA: '#1f93e4', colorB: '#0f6cb0' },
      { over: vee(150, '#f6fafd', '#0d1218', 40), smallLook: flat('#1b8fe0'), smallOpts: { over: vee(166, '#ffffff', '#0d1218', 52) } })],
  ['V20', 'Roundel', 'Heavy blades inside a thick blue ring on a round badge; works as an avatar.', {
    big: { plate: { ...DARK, bgShape: 'circle' }, pad: 0.36, layers: [{ ...BLUE, ...heavy({ ...G, cut: 1.2, R: 0.85, gap: 0.12 }) }],
      under: '<circle cx="256" cy="256" r="350" fill="none" stroke="#1f9ff5" stroke-width="54"/>', emblemScale: 0.64 },
    small: { plate: { ...DARK, bgShape: 'circle' }, pad: 0.3, layers: [{ ...heavy({ ...G, cut: 1.2, R: 0.95, gap: 0.21, core: 0.36 }), ...SMALL }],
      under: '<circle cx="256" cy="256" r="338" fill="none" stroke="#2aa9ff" stroke-width="44"/>' } }]
];

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const SMALL_SIZES = [16, 24, 32], BIG_SIZES = [48, 64, 128, 256];
  for (const [id, name, note, v] of VARIANTS) {
    const dir = join(HERE, `${id}-${name.toLowerCase().replace(/ /g, '-')}`);
    mkdirSync(dir, { recursive: true });
    const big = compose(v.big), small = compose(v.small);
    const emblem = compose(v.emblemLook ? { ...v.big, layers: [{ ...v.big.layers[0], ...v.emblemLook, colorMode: 'radial' }] } : v.big, false);
    writeFileSync(join(dir, 'icon.svg'), big);
    writeFileSync(join(dir, 'icon-small.svg'), small);
    writeFileSync(join(dir, 'vortex-arena-emblem.svg'), emblem);
    writeFileSync(join(dir, 'vortex-arena-1024.png'), renderPng(big, 1024));
    writeFileSync(join(dir, 'vortex-arena.ico'), encodeIco([
      ...SMALL_SIZES.map(size => ({ size, png: renderPng(small, size) })),
      ...BIG_SIZES.map(size => ({ size, png: renderPng(big, size) }))]));
    /* One-layer marks are pure Brand Studio settings: importable there, or usable as a vxbrand --spec. */
    if (v.big.layers.length === 1 && v.big.layers[0] !== invisible && !v.big.over && !v.big.under && !v.big.clip) {
      const icon = studio.vbMerge(spec, { ...v.big.layers[0], ...v.big.plate, padding: v.big.pad });
      writeFileSync(join(dir, 'brand-studio-settings.json'),
        JSON.stringify({ format: 'vortex-brand-studio/settings', version: 1, state: { icon } }, null, 2) + '\n');
    }
  }
  writeFileSync(join(HERE, 'variants.json'), JSON.stringify(VARIANTS.map(([id, name, note]) => ({ id, name, note })), null, 1) + '\n');
  console.log(`${VARIANTS.length} variations written to ${HERE}`);
}

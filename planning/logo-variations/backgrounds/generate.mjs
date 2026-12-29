/*
 * Draws 22 backgrounds for the Bold icon (V01), from none at all to patterned tiles.
 *
 *   node planning/logo-variations/backgrounds/generate.mjs [path-to-VortexBranding]
 *
 * Only the background differs: the blades are V01 from ../generate.mjs, drawn by the Brand Studio's own
 * generator. Every background has a second, simpler drawing for 16, 24 and 32 px.
 */
import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { VARIANTS, studio, spec, renderPng, encodeIco } from '../generate.mjs';

const HERE = dirname(fileURLToPath(import.meta.url));
const BOLD = VARIANTS[0][3];
const flat = c => ({ colorMode: 'solid', colorA: c });
const FROST = flat('#f6fafd');

/*
 * The blades, `size` px wide on the 512 canvas and centred on (cx, cy). `look` recolours them.
 * spin: centre on the axis the blades turn about (for round and patterned grounds) rather than on
 * their outline (for square tiles, where the outline has to look level).
 */
function blades(small, size, { look = {}, spin = false, cx = 256, cy = 256 } = {}) {
  const p = studio.vbMerge(spec, { ...(small ? BOLD.small : BOLD.big).layers[0], ...look });
  const svg = studio.IconGen.generate(p, { backdrop: false, ...(spin ? { centre: 'rotation' } : {}) });
  return svg.replace(/^<svg /, `<svg x="${cx - size / 2}" y="${cy - size / 2}" width="${size}" height="${size}" overflow="visible" `);
}

/* ------------------------------------------------------------------ shapes and paints */
const R = 112;                                                          // tile corner, 22% of 512
const tile = (fill, { inset = 0, r = R - inset, extra = '' } = {}) =>
  `<rect x="${inset}" y="${inset}" width="${512 - 2 * inset}" height="${512 - 2 * inset}" rx="${Math.max(0, r)}" fill="${fill}" ${extra}/>`;
const lin = (id, stops, angle = 90) => `<linearGradient id="${id}" gradientTransform="rotate(${angle} .5 .5)">${stop(stops)}</linearGradient>`;
const rad = (id, stops, at = 'cx=".5" cy=".5" r=".6"') => `<radialGradient id="${id}" ${at}>${stop(stops)}</radialGradient>`;
const stop = s => s.map(([o, c, a = 1]) => `<stop offset="${o}" stop-color="${c}" stop-opacity="${a}"/>`).join('');
const DARK = lin('dk', [[0, '#151a21'], [1, '#0b0f14']], 45);
const dk = 'url(#dk)';
const clipTile = body => `<clipPath id="t"><rect width="512" height="512" rx="${R}"/></clipPath><g clip-path="url(#t)">${body}</g>`;
const ngon = (n, r, rot, cx = 256, cy = 256) => Array.from({ length: n }, (_, i) => {
  const a = (rot + i * 360 / n) * Math.PI / 180;
  return `${(cx + r * Math.cos(a)).toFixed(1)},${(cy + r * Math.sin(a)).toFixed(1)}`;
}).join(' ');
/* A polygon with rounded corners: the same shape stroked in its own colour. */
const soft = (pts, fill, round) => `<polygon points="${pts}" fill="${fill}" stroke="${fill}" stroke-width="${round}" stroke-linejoin="round"/>`;

function hexMesh(r, colour, w) {
  let s = ''; const dx = r * Math.sqrt(3), dy = r * 1.5;
  for (let j = -1; j * dy < 540; j++) for (let i = -1; i * dx < 560; i++)
    s += `<polygon points="${ngon(6, r, 30, i * dx + (j & 1 ? dx / 2 : 0), j * dy)}"/>`;
  return `<g fill="none" stroke="${colour}" stroke-width="${w}">${s}</g>`;
}
function rays(n, colour, twist) {
  let s = '';
  for (let i = 0; i < n; i++) {
    const p = (r, a) => `${(256 + r * Math.cos(a)).toFixed(1)} ${(256 + r * Math.sin(a)).toFixed(1)}`;
    const a = 2 * Math.PI * i / n - 1.2, b = a + Math.PI / n;
    s += `<path d="M256 256Q${p(190, a - twist)} ${p(400, a)}L${p(400, b)}Q${p(190, b - twist)} 256 256Z"/>`;
  }
  return `<g fill="${colour}">${s}</g>`;
}

/* Each entry: id, name, note, (small) -> SVG body. */
export const BACKGROUNDS = [
  ['B01', 'None', 'No background. The blades use the whole icon, so they are the largest here.',
    s => blades(s, s ? 512 : 500)],
  ['B02', 'Blue Border', 'Dark tile with a solid Vortex Blue border.',
    s => DARK + tile('#1f9ff5') + tile(dk, { inset: s ? 32 : 26 }) + blades(s, s ? 400 : 396)],
  ['B03', 'Carbon', 'Flat Carbon grey with tighter corners: the plain tile the brand guide describes.',
    s => tile('#16191c', { r: 72 }) + blades(s, s ? 486 : 460)],
  ['B04', 'Steel Frame', 'Dark tile in a metal frame shaded like the VORTEX wordmark.',
    s => DARK + lin('st', [[0, '#ffffff'], [.5, '#c9d0d6'], [1, '#7d8995']]) + tile('url(#st)') + tile(dk, { inset: s ? 32 : 24 }) + blades(s, s ? 400 : 396)],
  ['B05', 'Inset Line', "The plain dark tile with a fine line just inside the edge. The line is dropped at 32 px and under.",
    s => DARK + tile(dk) + (s ? '' : tile('none', { inset: 24, r: 88, extra: 'stroke="#4b6075" stroke-width="5"' })) + blades(s, s ? 486 : 400)],
  ['B06', 'Disc', 'A dark round badge.',
    s => DARK + `<circle cx="256" cy="256" r="256" fill="${dk}"/>` + blades(s, s ? 420 : 404, { spin: true })],
  ['B07', 'Halo', 'Dark tile with a soft blue light behind the blades.',
    s => rad('h', s ? [[0, '#0f3a5c'], [.5, '#0b1f31'], [1, '#0a0f15']] : [[0, '#1a6fb0'], [.55, '#0f3352'], [1, '#0a0f15']], 'cx=".5" cy=".5" r=".68"') + tile('url(#h)') + blades(s, s ? 486 : 446, { look: s ? flat('#45b6ff') : { colorA: '#54bdff', colorB: '#2597e6' } })],
  ['B08', 'Hexagon', 'Dark hexagon with a blue edge.',
    s => DARK + soft(ngon(6, 238, 30), '#1f9ff5', 34) + soft(ngon(6, s ? 206 : 214, 30), dk, 30) + blades(s, s ? 366 : 352, { spin: true })],
  ['B09', 'Shield', "A dark five-sided plate that repeats the blades' own outline.",
    s => DARK + soft(ngon(5, 236, 90, 256, 232), dk, 52) + blades(s, s ? 404 : 392, { spin: true, cy: 232 })],
  ['B10', 'Cut Corner', "Square panel with one corner cut off, the shape of every panel in the game's menu.",
    s => DARK + `<path d="M0 0H512V${s ? 352 : 372}L${s ? 352 : 372} 512H0Z" fill="${dk}"/><path d="M512 ${s ? 416 : 412}V512H${s ? 416 : 412}Z" fill="#1f9ff5"/>` + blades(s, s ? 440 : 420, { cx: 244, cy: 246 })],
  ['B11', 'Outline', 'No tile: the blades on their own dark outline, so they hold up on any wallpaper.',
    s => { const o = c => ({ ...flat(c), strokeOn: true, strokeW: s ? 64 : 48, strokeColor: c, shadowOn: false, sheenOn: false }), z = s ? 446 : 456;
      return blades(s, z, { look: o('#0d1218') }) + `<circle cx="256" cy="244" r="112" fill="#0d1218"/>` + blades(s, z); }],
  ['B12', 'Frost', 'White tile with deeper blue blades; the light-mode look.',
    s => lin('f', [[0, '#ffffff'], [1, '#dde5ed']]) + tile('#b9c4cf') + tile('url(#f)', { inset: s ? 14 : 5 }) + blades(s, s ? 486 : 456, { look: s ? flat('#0b7fd4') : { colorA: '#1a93ec', colorB: '#0a6bb8', shadowOpacity: .16 } })],
  ['B13', 'Vortex Blue', 'White blades on a blue tile; easy to spot on dark and light taskbars.',
    s => lin('b', [[0, '#27a5fb'], [1, '#0a62a8']]) + tile('url(#b)') + blades(s, s ? 486 : 456, { look: FROST })],
  ['B14', 'Midnight', 'Deep navy tile: darker than Vortex Blue, warmer than black.',
    s => lin('n', [[0, '#15406d'], [1, '#081a2e']]) + tile('url(#n)') + blades(s, s ? 486 : 456, { look: s ? flat('#45b6ff') : { colorA: '#4cb9ff', colorB: '#2a9bea' } })],
  ['B15', 'Ion', 'White blades on a cyan to indigo sweep; the most colourful.',
    s => lin('i', [[0, '#22d3ee'], [.5, '#0f93ee'], [1, '#3d3bd1']], 45) + tile('url(#i)') + blades(s, s ? 486 : 456, { look: FROST })],
  ['B16', 'Blackout', 'Pure black with a hairline edge; disappears into black screens and leaves the blades.',
    s => tile('#2c3643') + tile('#000000', { inset: s ? 0 : 6 }) + blades(s, s ? 486 : 456)],
  ['B17', 'Spin Rays', 'Curved rays turning the same way as the blades.',
    s => clipTile(tile('#0b1016', { r: 0 }) + rays(s ? 5 : 10, s ? '#13293d' : '#14304a', -.55) + (s ? '' : rad('v', [[.14, '#0b1016', 1], [.42, '#0b1016', 0], [1, '#0b1016', .75]], 'cx=".5" cy=".5" r=".72"') + tile('url(#v)', { r: 0 }))) + blades(s, s ? 470 : 420, { spin: true, cy: 250 })],
  ['B18', 'Hex Mesh', 'Dark tile with a faint hexagon mesh, like arena floor plating. Plain at 32 px and under.',
    s => clipTile(tile('#0c1219', { r: 0 }) + (s ? '' : hexMesh(38, '#24506f', 4) + rad('v', [[.2, '#0c1219', .85], [1, '#0c1219', 0]], 'cx=".5" cy=".5" r=".75"') + tile('url(#v)', { r: 0 }))) + blades(s, s ? 486 : 430)],
  ['B19', 'Echo', 'A huge dim copy of the blades runs off the tile behind the real ones.',
    s => clipTile(tile('#0a0e13', { r: 0 }) + blades(s, 1080, { look: { ...flat(s ? '#122a3f' : '#12304a'), shadowOn: false, sheenOn: false }, spin: true, cx: 262, cy: 262 })) + blades(s, s ? 440 : 384, { spin: true, cy: 252 })],
  ['B20', 'Floodlights', 'Two stadium beams crossing over a lit arena floor. Only the floor light stays at 32 px and under.',
    s => clipTile(lin('g', [[0, '#0a1017'], [1, '#0c1a28']]) + tile('url(#g)', { r: 0 }) + lin('m', [[0, '#8fd6ff', .6], [.9, '#8fd6ff', 0]]) +
      (s ? '' : `<polygon points="10,-20 70,-20 430,520 180,520" fill="url(#m)"/><polygon points="502,-20 442,-20 82,520 332,520" fill="url(#m)"/>`) +
      rad('fl', [[0, '#2aa9ff', .75], [1, '#2aa9ff', 0]], 'cx=".5" cy=".5" r=".5"') + `<ellipse cx="256" cy="500" rx="300" ry="86" fill="url(#fl)"/>`) + blades(s, s ? 470 : 420, { cy: s ? 256 : 250 })],
  ['B21', 'Ember', 'White blades on Alert Orange; unmistakable, but no longer blue.',
    s => lin('e', [[0, '#ff7d52'], [1, '#c4321a']]) + tile('url(#e)') + blades(s, s ? 486 : 456, { look: FROST })],
  ['B22', 'Split', 'Dark and blue halves on the diagonal, with white blades across both.',
    s => clipTile(tile('#0d1218', { r: 0 }) + lin('p', [[0, '#27a5fb'], [1, '#0c6fc0']]) + `<polygon points="512,0 512,512 0,512" fill="url(#p)"/>`) + blades(s, s ? 486 : 440, { look: FROST })]
];

/* What ships today, for comparison: V01's own dark tile. */
export const TODAY = ['B00', 'Plain Dark', 'The plain dark tile the icon had before Inset Line.', s => DARK + tile(dk) + blades(s, s ? 486 : 461)];

function draw(body, small) {
  studio.resetUid();
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512">${body(small)}</svg>`;
}
export const folder = ([id, name]) => `${id}-${name.toLowerCase().replace(/ /g, '-')}`;

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const all = [TODAY, ...BACKGROUNDS], PARTS = 8, part = process.env.PART;
  if (part === undefined) {                       // rendering is one-threaded, so split it over eight processes
    await Promise.all(Array.from({ length: PARTS }, (_, i) =>
      promisify(execFile)(process.execPath, process.argv.slice(1), { env: { ...process.env, PART: String(i) } })));
    writeFileSync(join(HERE, 'backgrounds.json'), JSON.stringify(all.map(b => ({ id: b[0], name: b[1], note: b[2], folder: folder(b) })), null, 1) + '\n');
    console.log(`${BACKGROUNDS.length} backgrounds written to ${HERE}`);
  } else for (const b of all.filter((_, i) => i % PARTS === +part)) {
    const dir = join(HERE, folder(b)); mkdirSync(dir, { recursive: true });
    const big = draw(b[3], false), small = draw(b[3], true);
    writeFileSync(join(dir, 'icon.svg'), big);
    writeFileSync(join(dir, 'icon-small.svg'), small);
    const png = {};
    for (const n of [16, 20, 24, 32, 48, 64, 128, 256, 512]) writeFileSync(join(dir, `${n}.png`), png[n] = renderPng(n <= 32 ? small : big, n));
    writeFileSync(join(dir, 'vortex-arena.ico'), encodeIco([16, 20, 24, 32, 48, 64, 128, 256].map(size => ({ size, png: png[size] }))));
  }
}

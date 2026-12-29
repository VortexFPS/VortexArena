/*
 * Shows the backgrounds where people meet them. Run generate.mjs first.
 *
 *   node planning/logo-variations/backgrounds/places.mjs
 *
 * Writes overview.png (every background, large), places.png (all of them side by side in each place) and
 * <folder>/places.png (one background
 * across a mock desktop). Pages are plain HTML photographed by headless Chrome or Edge ($CHROME overrides).
 * Icons are the exact frames at their exact size, never scaled, so what you see is what the system shows.
 */
import { writeFileSync, readFileSync, existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

const HERE = dirname(fileURLToPath(import.meta.url));
const items = JSON.parse(readFileSync(join(HERE, 'backgrounds.json'), 'utf8'));
const CHROME = [process.env.CHROME, 'C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', '/usr/bin/google-chrome', '/usr/bin/chromium',
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'].filter(Boolean).find(existsSync);
if (!CHROME) throw new Error('Chrome or Edge not found: set CHROME');

const ico = (b, n, cls = '') => `<img class="${cls}" width="${n}" height="${n}" src="${b.folder}/${n}.png">`;
/* Neighbours: made-up apps, only there to give the icon company. */
const APPS = [['#f5b83d', 'M4 7h6l2 2h8v9H4z'], ['#4b8df8', 'M12 4a8 8 0 100 16 8 8 0 000-16zm0 4a4 4 0 110 8 4 4 0 010-8z'], ['#39a96b', 'M5 5h14v14H5zM8 9h8M8 13h8'],
  ['#8d63e8', 'M5 6h14v9H11l-4 4v-4H5z'], ['#e25563', 'M9 6l9 6-9 6z'], ['#5b6775', 'M5 6h14v12H5zM8 10l3 2-3 2']];
const app = (i, n) => { const [c, d] = APPS[i % APPS.length];
  return `<svg width="${n}" height="${n}" viewBox="0 0 24 24"><rect x="1" y="1" width="22" height="22" rx="5" fill="${c}"/><path d="${d}" fill="#fff" fill-opacity=".92" fill-rule="evenodd" transform="translate(4.2 4.2) scale(.65)"/></svg>`; };

const CSS = `*{box-sizing:border-box;margin:0}body{font:13px 'Segoe UI',system-ui,sans-serif;background:#1b1d21;color:#e8edf2;width:1400px}
img,svg{display:block}.scene{position:relative;width:1400px;height:900px;overflow:hidden}.p{position:absolute;overflow:hidden}
.tag{position:absolute;left:12px;top:10px;font-size:11px;padding:3px 8px;border-radius:4px;background:rgba(0,0,0,.55);color:#dfe6ee;z-index:5}
.night{background:radial-gradient(900px 500px at 75% 15%,#3b2a78 0,transparent 60%),radial-gradient(900px 600px at 15% 95%,#0f5d7c 0,transparent 60%),#10142b}
.sky{background:radial-gradient(500px 300px at 80% 0,#fff6dc 0,transparent 70%),linear-gradient(#8fc6ee,#e9f3f7 55%,#a9c79a 56%,#6f9d6a)}
.bloom{background:radial-gradient(420px 320px at 65% 60%,#58b7ff 0,transparent 70%),radial-gradient(600px 420px at 20% 30%,#2169d8 0,transparent 70%),#0d47b2}
.bar{position:absolute;left:0;right:0;bottom:0;height:48px;display:flex;justify-content:center;align-items:center;gap:4px}
.bar>div{width:42px;height:42px;display:grid;place-items:center;border-radius:5px;position:relative}
.bar .on::after{content:"";position:absolute;bottom:1px;width:16px;height:3px;border-radius:2px;background:#4cc2ff}
.dark{background:#1c1f24}.dark .on{background:#ffffff14}.light{background:#eff3f8}.light .on{background:#fff}.light .on::after{background:#0067c0}
.sc{position:absolute;width:84px;text-align:center;font-size:12px;color:#fff;text-shadow:0 1px 3px #000}.sc>*{margin:0 auto 5px}
.win{position:absolute;border-radius:9px;overflow:hidden;box-shadow:0 18px 50px #0009;border:1px solid #ffffff1c}
.tb{height:34px;display:flex;align-items:center;gap:9px;padding:0 12px;font-size:12px}.tb i{margin-left:auto;letter-spacing:16px;font-style:normal;opacity:.7}
.btn{display:inline-block;background:#1f9ff5;color:#04121d;font-weight:700;padding:9px 22px;border-radius:4px}.mut{opacity:.65}
.row{display:flex;align-items:center;gap:12px}.round{border-radius:50%}`;

const bar = (b, theme) => `<div class="bar ${theme}">${[5, 0, 1].map(i => `<div>${app(i, 24)}</div>`).join('')}<div class="on">${ico(b, 24)}</div>${[3, 4].map(i => `<div>${app(i, 24)}</div>`).join('')}</div>`;
const short = (inner, label, x, y) => `<div class="sc" style="left:${x}px;top:${y}px">${inner}${label}</div>`;

const scene = b => `<div class="scene">
<div class="p night" style="left:0;top:0;width:896px;height:556px"><span class="tag" style="left:auto;right:12px">Windows desktop, dark</span>
 ${short(app(0, 48), 'Projects', 14, 20)}${short(ico(b, 48), 'Vortex Arena', 14, 116)}${short(app(2, 48), 'Notes', 14, 212)}
 <div class="win" style="left:130px;top:56px;width:700px;height:400px;background:#14171c"><div class="tb" style="background:#1d2127">${ico(b, 16)}Vortex Arena<i>–☐✕</i></div>
  <div style="padding:34px 36px"><div class="row" style="gap:28px;align-items:flex-start">${ico(b, 128)}<div><div style="font-size:30px;font-weight:700">${b.id} ${b.name}</div>
  <p class="mut" style="font-size:15px;line-height:1.5;margin:8px 0 20px;max-width:440px">${b.note}</p><span class="btn">Play</span></div></div>
  <div class="row" style="margin-top:44px;gap:26px;align-items:flex-end">${[64, 48, 32, 24, 20, 16].map(n => `<div style="text-align:center">${ico(b, n)}<small class="mut" style="display:block;margin-top:7px">${n}</small></div>`).join('')}</div></div></div>
 ${bar(b, 'dark')}</div>
<div class="p sky" style="left:900px;top:0;width:500px;height:276px"><span class="tag">Windows desktop, light</span>
 ${short(app(0, 48), 'Projects', 60, 66)}${short(ico(b, 48), 'Vortex Arena', 160, 66)}${short(app(3, 48), 'Chat', 260, 66)}
 <div class="win" style="right:22px;top:150px;width:250px;background:#fbfcfe;color:#1b2229;border-color:#0002"><div class="tb">${ico(b, 16)}Vortex Arena<i>–☐✕</i></div></div>${bar(b, 'light')}</div>
<div class="p" style="left:900px;top:280px;width:500px;height:276px;background:#2a2d33"><span class="tag" style="top:auto;bottom:10px">Browser tabs and chat</span>
 <div class="row" style="background:#1a1c20;height:42px;padding:6px 10px 0;gap:4px;align-items:stretch">
  <div class="row" style="background:#2a2d33;border-radius:8px 8px 0 0;padding:0 14px;width:200px;gap:9px">${ico(b, 16)}Vortex Arena</div><div class="row mut" style="padding:0 14px;gap:9px">${app(2, 16)}Patch notes</div></div>
 <div class="row" style="background:#dfe3e8;color:#1b2229;height:42px;padding:6px 10px 0;gap:4px;align-items:stretch">
  <div class="row" style="background:#fff;border-radius:8px 8px 0 0;padding:0 14px;width:200px;gap:9px">${ico(b, 16)}Vortex Arena</div><div class="row mut" style="padding:0 14px;gap:9px">${app(2, 16)}Patch notes</div></div>
 <div style="padding:18px"><div class="row">${ico(b, 48, 'round')}<div><b>Vortex Arena</b> <small class="mut">Today at 8:14 PM</small><div style="margin-top:3px">Duel ladder opens in ten minutes.</div></div></div>
 <div class="row mut" style="margin-top:14px">${app(4, 48).replace('<svg', '<svg style="border-radius:50%"')}<div><b>Kestrel</b><div style="margin-top:3px">On my way.</div></div></div></div></div>
<div class="p bloom" style="left:0;top:560px;width:556px;height:340px"><span class="tag">macOS dock</span>
 <div class="row" style="position:absolute;left:50%;transform:translateX(-50%);bottom:26px;padding:10px 14px;border-radius:22px;background:#ffffff38;border:1px solid #ffffff55;gap:12px">${app(0, 64)}${app(1, 64)}${ico(b, 64)}${app(3, 64)}${app(4, 64)}</div>
 <div style="position:absolute;left:0;right:0;top:64px;display:grid;place-items:center">${ico(b, 128)}</div></div>
<div class="p" style="left:560px;top:560px;width:336px;height:340px;background:#0b0e13"><span class="tag">Game library</span>
 <div style="position:absolute;top:56px;left:18px;right:18px;display:grid;gap:8px">${[[ico(b, 32), 'Vortex Arena', 'Playing now'], [app(4, 32), 'Night Relay', '3 hours'], [app(1, 32), 'Orbit Golf', '12 hours'], [app(3, 32), 'Paper Kings', 'Not played']].map(([i, n, t], k) =>
  `<div class="row" style="padding:11px;border-radius:6px;background:${k ? 'transparent' : '#16202b'}">${i}<div><b>${n}</b><div class="mut" style="font-size:12px">${t}</div></div></div>`).join('')}</div></div>
<div class="p" style="left:900px;top:560px;width:500px;height:340px;background:#fff;color:#111a22"><span class="tag">Web page, light</span>
 <div style="display:grid;place-items:center;text-align:center;padding-top:48px">${ico(b, 128)}<div style="font-size:26px;font-weight:700;margin:14px 0 4px">Vortex Arena</div><p class="mut" style="margin-bottom:14px">Fast arena combat. Free and open source.</p><span class="btn">Download</span></div></div></div>`;

const COL = 72, LEFT = 150, WIDE = LEFT + COL * items.length + 10;
const strip = (label, css, h, cell) => `<div style="display:flex;height:${h}px;align-items:center"><div style="width:${LEFT}px;padding-left:14px;font-weight:600">${label}</div><div style="display:flex;height:100%;${css}">${items.map(b => `<div style="width:${COL}px;display:grid;place-items:center">${cell(b)}</div>`).join('')}</div></div>`;
const all = `<style>${CSS}body{width:${WIDE}px;padding:10px 0}</style>
${strip('', '', 62, b => `<div style="text-align:center;font-size:12px;line-height:1.35"><b style="font-size:15px">${b.id}</b><br>${b.name}</div>`)}
${strip('Dark taskbar', 'background:#1c1f24', 56, b => ico(b, 24))}<p style="height:6px"></p>
${strip('Light taskbar', 'background:#eff3f8', 56, b => ico(b, 24))}<p style="height:6px"></p>
${strip('Title bar, tab', 'background:linear-gradient(#1d2127 50%,#fbfcfe 50%)', 72, b => `<div style="display:grid;gap:20px">${ico(b, 16)}${ico(b, 16)}</div>`)}<p style="height:6px"></p>
${strip('Dark wallpaper', 'background:linear-gradient(100deg,#0f5d7c,#10142b 40%,#3b2a78)', 84, b => ico(b, 48))}<p style="height:6px"></p>
${strip('Blue wallpaper', 'background:linear-gradient(100deg,#0d47b2,#58b7ff 55%,#2169d8)', 84, b => ico(b, 48))}<p style="height:6px"></p>
${strip('Light wallpaper', 'background:linear-gradient(#8fc6ee,#e9f3f7 60%,#a9c79a)', 84, b => ico(b, 48))}<p style="height:6px"></p>
${strip('Chat avatar', 'background:#2a2d33', 76, b => ico(b, 48, 'round'))}<p style="height:6px"></p>
${strip('Dock, library', 'background:#0b0e13', 88, b => ico(b, 64))}`;

const large = `<style>body{width:1500px;padding:16px;background:#5d6570}</style><div style="display:grid;grid-template-columns:repeat(6,1fr);gap:14px">${items.map(b =>
  `<div style="background:#6b7480;border-radius:8px;padding:18px 14px;height:250px">${ico(b, 128).replace('<img', '<img style="margin:0 auto 14px"')}<b style="font-size:15px">${b.id} ${b.name}</b><div style="font-size:12px;line-height:1.35;margin-top:3px">${b.note}</div></div>`).join('')}</div>`;

const tmp = mkdtempSync(join(tmpdir(), 'places-'));
const run = promisify(execFile);
let n = 0;
async function shoot(html, out, w, h) {
  const k = n++, page = join(tmp, `${k}.html`);
  writeFileSync(page, `<!doctype html><meta charset="utf-8"><base href="${pathToFileURL(HERE)}/"><style>${CSS}</style>${html}`);
  await run(CHROME, ['--headless=new', '--disable-gpu', '--hide-scrollbars', '--allow-file-access-from-files', '--force-device-scale-factor=1',
    `--user-data-dir=${join(tmp, 'profile' + k)}`, `--window-size=${w},${h}`, `--screenshot=${out}`, pathToFileURL(page).href]);
}
try {
  const jobs = [[large, join(HERE, 'overview.png'), 1500, 1074], [all, join(HERE, 'places.png'), WIDE, 710], ...items.map(b => [scene(b), join(HERE, b.folder, 'places.png'), 1400, 900])];
  await Promise.all(Array.from({ length: 6 }, async () => { for (let j; (j = jobs.shift());) await shoot(...j); }));
  console.log(`${items.length + 2} pictures written`);
} finally { rmSync(tmp, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); }

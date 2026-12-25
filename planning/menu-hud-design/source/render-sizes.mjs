// Renders the "sizes" screens (bw3.js) at one menu size, and reports clipped, overlapping or too-small text.
//   npm i --no-save playwright-core     (uses the Chrome already installed)
//   node render-sizes.mjs <size> <screen>[:home slot]...     size: 1 = as in the third round, 0.85, 0.75, 0.65
//   node render-sizes.mjs 0.75 home:pickup servers           -> ./out/bw3-0.75-home-pickup.png ...
//   DPR=1.3333 renders the same page for a 1440p display. BG=m_ctf picks the match picture behind "voice".
import http from 'http'; import fs from 'fs'; import path from 'path'; import {fileURLToPath} from 'url'; import {chromium} from 'playwright-core';
const root = path.dirname(fileURLToPath(import.meta.url)), [k, ...screens] = process.argv.slice(2);
const types = {'.js':'text/javascript','.css':'text/css','.html':'text/html','.svg':'image/svg+xml','.png':'image/png','.jpg':'image/jpeg','.woff2':'font/woff2'};
const server = http.createServer((q, a) => {
  const f = path.join(root, decodeURIComponent(q.url.split('?')[0]));
  if (!f.startsWith(root + path.sep) || !fs.existsSync(f) || fs.statSync(f).isDirectory()) { a.writeHead(404); return a.end(); }
  a.writeHead(200, {'content-type': types[path.extname(f)] || 'application/octet-stream'}); fs.createReadStream(f).pipe(a);
});
await new Promise(r => server.listen(0, '127.0.0.1', r)); fs.mkdirSync(path.join(root, 'out'), {recursive: true});
const b = await chromium.launch({channel: 'chrome'});
await Promise.all(screens.map(async n => {
  const [screen, slot] = n.split(':'), p = await b.newPage({viewport: {width: 1920, height: 1080}, deviceScaleFactor: +(process.env.DPR || 1)}), say = m => console.log(n, m);
  p.on('pageerror', e => say('ERROR ' + e.message)); p.on('response', r => r.status() >= 400 && say(r.status() + ' ' + r.url()));
  await p.goto(`http://127.0.0.1:${server.address().port}/index3.html?s=${screen}&k=${k}${slot ? '&slot=' + slot : ''}${process.env.BG ? '&bg=' + process.env.BG : ''}`);
  await p.waitForFunction(() => document.title === 'ready'); await p.waitForLoadState('networkidle');
  const bad = await p.evaluate(k => {
    const out = [], box = e => e.getBoundingClientRect(), root = box(document.getElementById('s'));
    for (const e of document.querySelectorAll('#s *')) {
      const c = getComputedStyle(e), r = box(e), text = e.textContent.trim().slice(0, 30);
      if ([...e.childNodes].some(x => x.nodeType === 3 && x.textContent.trim())) {
        if (r.width && (r.right > root.right + 1 || r.bottom > root.bottom + 1 || r.left < -1 || r.top < -1)) out.push('OFF SCREEN ' + text);
        if (e.scrollWidth > e.clientWidth + 2 && c.display !== 'inline' && e.clientWidth) out.push('TOO WIDE ' + text);
        if (parseFloat(c.fontSize) * k < 11.9) out.push('SMALL TEXT ' + text);
      }
      if (['pane', 'pn', 'solid'].some(x => e.classList.contains(x)) && e.scrollHeight > e.clientHeight + 3) out.push('TOO TALL ' + text);
    }
    const P = [...document.querySelectorAll('#s .pn')].map(e => [e.textContent.trim().slice(0, 14), box(e)]);
    P.forEach(([t, a], i) => P.slice(i + 1).forEach(([u, c]) => { if (a.left < c.right - 1 && c.left < a.right - 1 && a.top < c.bottom - 1 && c.top < a.bottom - 1) out.push(`OVERLAP ${t} / ${u}`); }));
    return out;
  }, +k);
  say(bad.length ? bad.join(' | ') : 'clean');
  await p.screenshot({path: path.join(root, 'out', `bw3-${k}-${n.replace(':', '-')}.png`)});
}));
await b.close(); server.close();

// Renders the mockups to 1920x1080 images and reports missing files, clipped text and page errors.
//   npm i --no-save playwright-core     (uses the Chrome already installed)
//   node render.mjs [theme] [screen...]   -> ./out/<theme>-<screen>.png
//   node render.mjs --serve               -> browse index.html?t=<theme>&s=<screen> yourself
import http from 'http'; import fs from 'fs'; import path from 'path'; import {fileURLToPath} from 'url';
const root = path.dirname(fileURLToPath(import.meta.url));
const types = {'.js':'text/javascript','.css':'text/css','.html':'text/html','.svg':'image/svg+xml','.png':'image/png','.jpg':'image/jpeg','.woff2':'font/woff2'};
const server = http.createServer((q, a) => {
  const f = path.join(root, decodeURIComponent(q.url.split('?')[0]));
  if (!f.startsWith(root + path.sep) || !fs.existsSync(f) || fs.statSync(f).isDirectory()) { a.writeHead(404); return a.end(); }
  a.writeHead(200, {'content-type': types[path.extname(f)] || 'application/octet-stream'}); fs.createReadStream(f).pipe(a);
});
const args = process.argv.slice(2);
await new Promise(r => server.listen(args[0] === '--serve' ? 8099 : 0, '127.0.0.1', r));
const base = `http://127.0.0.1:${server.address().port}/`;
if (args[0] === '--serve') console.log(`${base}index.html?t=bw2&s=home`);
else {
  const {chromium} = await import('playwright-core');
  const themes = args[0] ? [args[0]] : ['bw2', 'breakwater', 'riptide', 'whitecap', 'slipstream', 'undertow', 'matchday', 'bulkhead', 'iris', 'ledger'];
  fs.mkdirSync(path.join(root, 'out'), {recursive: true});
  const b = await chromium.launch({channel: 'chrome'});
  for (const t of themes) {
    const probe = await b.newPage(); await probe.goto(`${base}index.html?t=${t}&s=home`);
    const screens = args.length > 1 ? args.slice(1) : await probe.evaluate(async t => Object.keys((await import(`/${t}.js`)).screens), t);
    await probe.close();
    await Promise.all(screens.map(async s => {
      const p = await b.newPage({viewport: {width: 1920, height: 1080}}); const say = m => console.log(t, s, m);
      p.on('pageerror', e => say('ERROR ' + e.message)); p.on('response', r => r.status() >= 400 && say(r.status() + ' ' + r.url()));
      await p.goto(`${base}index.html?t=${t}&s=${s}`); await p.waitForFunction(() => document.title === 'ready'); await p.waitForLoadState('networkidle');
      // Wait for every picture, including the ones CSS uses, so a slow file cannot be missing from the image.
      await p.evaluate(async () => { const urls = new Set([...document.images].map(i => i.src)); for (const e of document.querySelectorAll('#s, #s *')) { const c = getComputedStyle(e); for (const m of (c.backgroundImage + c.maskImage).matchAll(/url\("([^"]+)"\)/g)) urls.add(m[1]); }
        await Promise.all([...urls].map(u => { const i = new Image(); i.src = u; return i.decode().catch(() => {}); })); await document.fonts.ready; await new Promise(f => requestAnimationFrame(() => requestAnimationFrame(f))); });
      for (const m of await p.evaluate(() => [...document.querySelectorAll('#s *')].filter(e => [...e.childNodes].some(c => c.nodeType === 3 && c.textContent.trim())).filter(e => { const r = e.getBoundingClientRect(); return r.width && (r.right > 1921 || r.bottom > 1081 || r.left < -1 || r.top < -1); }).map(e => 'OFF SCREEN ' + e.textContent.trim().slice(0, 40)))) say(m);
      await p.screenshot({path: path.join(root, 'out', `${t}-${s}.png`)}); await p.close();
    }));
    console.log('done', t, screens.join(' '));
  }
  await b.close(); server.close();
}

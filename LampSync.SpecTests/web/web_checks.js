// Runs the real phone web app (web/index.html) and the real board page (firmware/lamp_hub/page.h) in Chromium,
// each served by a fake laptop / fake board on loopback that records every request.
//   node LampSync.SpecTests/web/web_checks.js [caseName]
const assert = require('assert'), fs = require('fs'), http = require('http'), path = require('path');
const { chromium } = require('playwright');
const root = path.join(__dirname, '..', '..');
const read = f => fs.readFileSync(path.join(root, f));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const TOKEN = '0123456789abcdef0123456789abcdef';
const SAFE = new RegExp(/SafeQuery = new Regex\(@"([^"]+)"\)/.exec(read('Remote/RemoteServer.cs').toString())[1]);
const PAGE = /R"HTML\(([\s\S]*?)\)HTML"/.exec(read('firmware/lamp_hub/page.h').toString())[1];

// the replies' shapes: RemoteServer.State() and lamp_hub.ino stateJson()
const pcState = () => ({ online: 2, choice: 'colour', doing: 'Your colour', mode: 'colour', fx: 23, steps: 5, single: false, sync: false, music: false, pingpong: false, cover: false, bpm: null,
  lamps: [{ name: 'Left', on: true, power: true, colour: '#ff0000', colourName: 'red', level: 2, found: true }, { name: 'Right', on: false, power: true, colour: '#000000', colourName: '', level: 1, found: true }] });
const boardState = () => ({ id: 'F958', v: 3, drives: 'ab', names: ['Left', 'Right'], ssid: 'home', rssi: -50, ip: '127.0.0.1', setup: false, irpow: 0, mode: 'colour', fx: 23, steps: 5, speed: 4, onr: 30, locked: false, sync: false,
  lamps: [{ power: true, on: true, shown: 4, colour: 4, level: 2, at: 2 }, { power: true, on: false, shown: 6, colour: 6, level: 1, at: 1 }] });

let fake, browser, pcUrl, boardUrl;
const reset = () => { fake = { state: pcState(), board: boardState(), seen: [], down: false, deny: null, pair: 'pending', nets: [] }; };
function serve(handler) {
  const s = http.createServer((req, res) => {
    let body = ''; req.on('data', d => body += d); req.on('end', () => {
      const u = new URL(req.url, 'http://x');
      fake.seen.push({ method: req.method, path: u.pathname, url: req.url, q: u.searchParams, key: req.headers['x-key'], body });
      if (fake.down) return req.socket.destroy();
      const [code, type, data] = handler(u);
      res.writeHead(code, { 'Content-Type': type, 'Cache-Control': 'no-store' }); res.end(data);
    });
  });
  return new Promise(r => s.listen(0, '127.0.0.1', () => r(s)));
}
const json = (o, code = 200) => [code, 'application/json', JSON.stringify(o)];
const text = (s, type = 'text/plain') => [200, type + '; charset=utf-8', s];
function pc(u) {
  const p = u.pathname;
  if (p === '/') return text(read('web/index.html'), 'text/html');
  if (p === '/manifest.webmanifest') return text(read('web/manifest.webmanifest'), 'application/manifest+json');
  if (p === '/icon.png') return [200, 'image/png', read('web/icon.png')];
  if (p === '/api/pair') return json({ id: 'abc', code: '4821', name: u.searchParams.get('name'), expiresIn: 300 });
  if (p === '/api/pair/status') return json(fake.pair === 'approved' ? { status: 'approved', token: TOKEN } : { status: fake.pair });
  if (fake.viewOnly && p.startsWith('/api/') && p !== '/api/state') return json({ error: 'This device may look but not control' }, 403);
  if (p.startsWith('/api/')) return fake.deny ? json({ error: fake.deny[1] }, fake.deny[0]) : json(fake.state);
  return [404, 'text/plain', 'Not found'];
}
function board(u) {
  const p = u.pathname;
  if (p === '/') return text(PAGE, 'text/html');
  if (p === '/state') return json(fake.board);
  if (p === '/scan') return json({ nets: fake.nets });
  if (p === '/wifistatus') return json({ trying: false, result: 'ok 192.168.1.9' });
  return text('ok');
}

async function open(url, { key = TOKEN, width = 390, height = 844, scheme = 'dark' } = {}) {
  const ctx = await browser.newContext({ viewport: { width, height }, hasTouch: true, colorScheme: scheme });
  await ctx.addInitScript(k => {
    if (!sessionStorage.seeded) { sessionStorage.seeded = 1; if (k) localStorage.k = k; }
    window.__hidden = false; Object.defineProperty(document, 'hidden', { get: () => window.__hidden });
  }, key);
  const page = await ctx.newPage();
  page.errors = []; page.on('pageerror', e => page.errors.push(e.message));
  await page.goto(url);
  return page;
}
const ready = async page => { await page.waitForSelector('#lamps .lamp'); return page; };
const app = async o => ready(await open(pcUrl, o));
const lampsPage = async o => ready(await open(boardUrl, o));
const controls = () => fake.seen.filter(r => r.path.startsWith('/api/') && r.path !== '/api/state').map(r => r.path + (r.q.has('q') ? ' ' + r.q.get('q') : r.q.has('on') ? ' on=' + r.q.get('on') : r.q.has('v') ? ' v=' + r.q.get('v') : ''));
const cmds = () => fake.seen.filter(r => r.path === '/cmd').map(r => r.url);
const count = p => fake.seen.filter(r => r.path === p).length;
// one tap (or other action), then what it sent
async function sent(act, log = controls, wait = 500) { fake.seen.length = 0; await act(); await sleep(wait); return log(); }
// where the i-th match is, read in one go: the app redraws these after every reply
const box = (page, sel, i) => page.evaluate(([sel, i]) => { const e = document.querySelectorAll(sel)[i]; e.scrollIntoView({ block: 'center' }); const r = e.getBoundingClientRect(); return { x: r.x, y: r.y, width: r.width, height: r.height }; }, [sel, i]);
// ---------- hostile names ----------
const ITERATIONS = 200, SEED = 20261221;
function hostileNames() {
  let a = SEED; const rnd = n => { a |= 0; a = a + 0x6D2B79F5 | 0; let t = Math.imul(a ^ a >>> 15, 1 | a); t ^= t + Math.imul(t ^ t >>> 7, 61 | t); return Math.floor((t ^ t >>> 14) / 4294967296 * n); };
  const parts = ['<', '>', '"', "'", '&', '`', '=', ' ', 'a', 'Z', '7', '/', '<img src=x onerror="window.__pwn=1">', '<script>window.__pwn=1</script>', '<svg onload=window.__pwn=1>',
    '" autofocus onfocus="window.__pwn=1', "'><b>", '</div>', '&lt;', '\u{1F4A1}', '\u05D0\u05D1\u05D2', '\u202E', 'x'.repeat(80), '${window.__pwn=1}'];
  return Array.from({ length: ITERATIONS }, (_, i) => i === 0 ? '' : i === 1 ? '<img src=x onerror="window.__pwn=1">' : Array.from({ length: rnd(8) }, () => parts[rnd(parts.length)]).join(''));
}

// ---------- phone web app ----------
async function webPages() {
  const page = await app();
  const shown = () => page.$$eval('.page.show', x => x.map(p => p.id));
  assert.deepStrictEqual(await shown(), ['p-lamps']);
  await page.tap('#gear'); assert.deepStrictEqual(await shown(), ['p-more']);
  assert.strictEqual(await page.textContent('#host'), new URL(pcUrl).host);
  assert.strictEqual(await page.isVisible('#choice'), false);
  await page.tap('#done'); assert.deepStrictEqual(await shown(), ['p-lamps']);
  assert.strictEqual(await page.isVisible('#lock'), false);
  assert.strictEqual(await page.textContent('#status'), 'Your colour');
  assert.deepStrictEqual(page.errors, []);
}
async function webLampControls() {
  const page = await app();
  for (const c of ['auto', 'screen', 'music', 'colour']) assert.deepStrictEqual(await sent(() => page.tap(`#choice button[data-c=${c}]`)), ['/api/choice v=' + c]);
  assert.deepStrictEqual(await sent(() => page.tap('#power')), ['/api/power on=0']);
  assert.deepStrictEqual(await sent(() => page.tap('#colors button[data-c="12"]')), ['/api/cmd lamp=both&c=12']);
  assert.deepStrictEqual(await sent(() => page.tap('#levels button[data-l="3"]')), ['/api/cmd lamp=both&lvl=3']);
  await page.tap('.lamp[data-i="1"]');
  assert.deepStrictEqual(await sent(() => page.tap('#colors button[data-c="7"]')), ['/api/cmd lamp=b&c=7']);
  assert.deepStrictEqual(await sent(() => page.tap('#levels button[data-l="0"]')), ['/api/cmd lamp=b&lvl=0']);
  await page.tap('#gear');
  assert.deepStrictEqual(await sent(() => page.tap('#sw-a')), ['/api/cmd lamp=a&power=0']);
  for (const m of ['rainbow', 'party', 'fx']) assert.deepStrictEqual(await sent(() => page.tap(`#modes button[data-m=${m}]`)), ['/api/cmd mode=' + m]);
  for (const f of [11, 15, 19, 23]) assert.deepStrictEqual(await sent(() => page.tap(`#fx button[data-f="${f}"]`)), ['/api/cmd fx=' + f]);
  assert.strictEqual(await page.locator('#colors button').count(), 16);
}
async function webOutsideColour() {   // colour and brightness show only where they do something; a lost lamp is named
  fake.state.choice = 'auto'; fake.state.doing = 'Following the music'; fake.state.lamps[0].found = false;
  const page = await app();
  assert.strictEqual(await page.isVisible('#colourBox'), false);   // no brightness while following; the wheel stays
  assert.ok(await page.isVisible('#colors'));
  assert.strictEqual(await page.textContent('#status'), 'Following the music');
  assert.strictEqual(await page.textContent('#missing'), 'Left lamp not found. Check that it has power.');
  assert.ok(await page.isEnabled('.lamp[data-i="0"]'));   // a lamp can be picked for the wheel; picking sends nothing
  assert.deepStrictEqual(await sent(() => page.tap('.lamp[data-i="0"]', { force: true })), []);
}
async function webScenes() {
  const page = await app(); await page.tap('#gear');
  const scene = i => sent(() => page.tap(`.scene[data-s="${i}"]`), controls, 900);
  assert.deepStrictEqual(await scene(0), ['/api/cmd lamp=both&c=7', '/api/cmd lamp=both&lvl=4']);
  assert.deepStrictEqual(await scene(2), ['/api/cmd lamp=both&c=16', '/api/cmd lamp=both&lvl=0']);
  assert.deepStrictEqual(await scene(3), ['/api/cmd mode=party']);
}
async function webSyncSwitches() {
  const page = await app(); await page.tap('#gear');
  for (const k of ['pingpong', 'cover']) {
    assert.deepStrictEqual(await sent(() => page.tap('#sw-' + k)), [`/api/${k} on=1`]);
    fake.state[k] = true; await page.waitForSelector(`#sw-${k}.on`);
    assert.deepStrictEqual(await sent(() => page.tap('#sw-' + k)), [`/api/${k} on=0`]);
  }
  fake.state.music = true; fake.state.bpm = 128;
  await page.waitForFunction(() => document.querySelector('#bpm').textContent === '128 BPM');
}
async function webSafeQuery() {   // every control that sends q, every step count: what goes in q passes the server's filter
  for (const steps of [2, 5, 10]) {
    reset(); fake.state.steps = steps; const page = await app(); fake.seen.length = 0;
    for (const sel of ['#colors button', '#levels button']) for (let i = 0, n = await page.locator(sel).count(); i < n; i++) await page.locator(sel).nth(i).tap();
    await page.tap('#gear');
    for (const sel of ['#modes button', '#fx button', '#power-rows .sw']) for (let i = 0, n = await page.locator(sel).count(); i < n; i++) await page.locator(sel).nth(i).tap();
    await page.tap('.scene[data-s="0"]'); await sleep(900);
    const qs = fake.seen.filter(r => r.path === '/api/cmd').map(r => r.q.get('q'));
    assert.ok(qs.length > 25, 'only ' + qs.length);
    for (const q of qs) assert.ok(SAFE.test(q), `server would refuse ${q}`);
    await page.context().close();
  }
}
async function webPairing() {
  const page = await open(pcUrl, { key: '' });
  await page.waitForSelector('#lock.show');
  await sleep(1700);
  assert.strictEqual(count('/api/state'), 0, 'asked for state without a token');
  await page.fill('#pairName', 'Kitchen phone'); await page.tap('#pairBtn');
  await page.waitForSelector('#pairCode:has-text("4821")', { state: 'attached' });
  assert.strictEqual(fake.seen.find(r => r.path === '/api/pair').q.get('name'), 'Kitchen phone');
  await page.waitForFunction(() => localStorage.name === 'Kitchen phone');
  fake.pair = 'approved';
  await page.waitForSelector('#lamps .lamp', { timeout: 5000 });
  assert.strictEqual(await page.evaluate(() => localStorage.k), TOKEN);
  assert.strictEqual(await page.isVisible('#lock'), false);
  assert.strictEqual(fake.seen.filter(r => r.path === '/api/state').pop().key, TOKEN);
  assert.ok(fake.seen.filter(r => r.path === '/api/pair/status').every(r => r.q.get('id') === 'abc'));
}
async function webPairCodeStays() {
  const page = await open(pcUrl, { key: '' });
  await page.tap('#pairBtn'); await page.waitForSelector('#pairCode:has-text("4821")');
  await sleep(1800);
  await fixedGap( async () => assert.ok(await page.isVisible('#pairCode'), 'the code was hidden while still waiting'));
}
async function webPairRefused() {
  const page = await open(pcUrl, { key: '' });
  await page.tap('#pairBtn'); fake.pair = 'denied';
  await page.waitForSelector('#lockMsg:has-text("The PC said no.")', { timeout: 5000 });
  fake.pair = 'unknown'; await page.tap('#pairBtn');
  await page.waitForSelector('#lockMsg:has-text("timed out")', { timeout: 5000 });
  assert.strictEqual(await page.evaluate(() => localStorage.k), undefined);
}
async function webAccessRemoved() {
  const page = await app();
  fake.deny = [401, 'Not approved. Ask for access, then approve it on the laptop.'];
  await page.waitForSelector('#lock.show');
  assert.strictEqual(await page.evaluate(() => localStorage.k), undefined);
  assert.match(await page.textContent('#lockMsg'), /Not approved/);
  await sleep(1700); fake.seen.length = 0; await sleep(1700);
  assert.strictEqual(fake.seen.length, 0, 'kept calling without a token');
}
async function webAccessRefused() {
  const page = await app();
  fake.deny = [403, 'This device may look but not control'];
  await page.waitForSelector('#lock.show');
  assert.strictEqual(await page.textContent('#lockMsg'), 'This device may look but not control');
  assert.strictEqual(await page.evaluate(() => localStorage.k), TOKEN);
  fake.deny = null;
  await page.waitForSelector('#lock', { state: 'hidden' });
}
async function webAccessRestored() {   // the laptop's Disable then Enable, or Block every other device on then off
  const page = await app();
  fake.deny = [401, 'This laptop has blocked other devices'];
  await page.waitForSelector('#lock.show');
  fake.deny = null; await sleep(1800);
  await knownGap('F-WEB-04', async () => assert.strictEqual(await page.isVisible('#lock'), false, 'still asks to pair after access came back'));
}
async function webOffline() {
  const page = await app();
  fake.down = true;
  await page.waitForSelector('#banner.show');
  assert.strictEqual(await page.textContent('#status'), 'Can’t reach your PC');
  assert.strictEqual(await page.evaluate(() => localStorage.k), TOKEN);
  fake.down = false;
  await page.waitForSelector('#banner', { state: 'hidden' });
  await page.waitForSelector('#dot.on');
}
async function webPolling() {
  const page = await app(); fake.seen.length = 0;
  await sleep(6100);
  const n = count('/api/state'); assert.ok(n >= 3 && n <= 5, `${n} polls in 6.1 s`);
  await page.evaluate(() => window.__hidden = true); await sleep(100); fake.seen.length = 0;
  await sleep(3200);
  assert.strictEqual(fake.seen.length, 0, 'still polling while hidden');
  await page.evaluate(() => window.__hidden = false); await sleep(1700);
  assert.ok(count('/api/state') >= 1);
}
async function webOneLamp() {
  fake.state.single = true; const page = await app();
  await page.tap('.lamp[data-i="1"]', { force: true });
  assert.deepStrictEqual(await sent(() => page.tap('#colors button[data-c="4"]')), ['/api/cmd lamp=both&c=4']);
}
async function webOneLampTarget() {   // a lamp picked before the laptop said "one IR LED" must not stay picked
  const page = await app();
  await page.tap('.lamp[data-i="1"]');
  fake.state.single = true;
  await page.waitForSelector('#forWhom:has-text("both lamps")');
  assert.deepStrictEqual(await sent(() => page.tap('#colors button[data-c="4"]')), ['/api/cmd lamp=both&c=4']);
}
async function webSteps() {   // the number of brightness steps comes from the laptop
  fake.state.steps = 3; const page = await app();
  assert.strictEqual(await page.locator('#levels button').count(), 3);
  fake.state.steps = 10; await page.waitForFunction(() => document.querySelectorAll('#levels button').length === 10);
  fake.state.choice = 'screen'; await page.waitForSelector('#levels', { state: 'hidden' });
}
async function webMovie() {
  const page = await app(); await page.tap('#gear');
  const s = await sent(() => page.tap('.scene[data-s="1"]'), controls, 900);
  setup(s.length > 0, 'the Movie tap sent nothing');
  await knownGap('F-WEB-02', async () => assert.ok(s.includes('/api/sync on=1'), 'Movie sent only ' + s.join(', ')));
}
async function webNamesEscaped() {
  const page = await app(), names = hostileNames();
  const bad = await page.evaluate(names => {
    const base = JSON.stringify(S), shape = () => document.querySelectorAll('#lamps *, #power-rows *').length, bad = [];
    S = JSON.parse(base); draw(); const normal = shape();
    names.forEach((n, i) => {
      S = JSON.parse(base); S.lamps[0].name = n; S.lamps[1].name = n; draw();
      const shown = document.querySelector('#lamps b'), label = document.querySelector('#lamps .lamp');
      if (shape() !== normal || shown.textContent !== n || label.getAttribute('aria-label') !== n) bad.push(i);
    });
    S = JSON.parse(base); S.lamps[0].name = names[1]; draw();
    return bad;
  }, names);
  await sleep(300);
  const ran = await page.evaluate(() => window.__pwn === 1);
  assert.ok(!ran, 'a lamp name ran a script');
  assert.deepStrictEqual(bad, [], `seed ${SEED}: ${bad.length} of ${ITERATIONS} names changed the page, first at iteration ${bad[0]}: ${JSON.stringify(names[bad[0]])}`);
}
async function webNameCannotStealToken() {   // end to end: the name arrives in /api/state and its script would read the token
  fake.state.lamps[0].name = '<img src=x onerror="fetch(\'/stolen?\'+localStorage.k)">';
  const page = await app(); await sleep(500);
  setup((await page.getAttribute('#lamps .lamp', 'aria-label') || '').length > 0 && count('/api/state') > 0, 'the state never reached the page');
  assert.ok(!fake.seen.some(r => r.url === '/stolen?' + TOKEN), 'the token was sent out by a lamp name');
}
const names = sel => els => els.map(e => (e.getAttribute('aria-label') || e.textContent).trim());
async function webNames() {
  const page = await app();
  assert.deepStrictEqual(await page.$$eval('#choice button', names()), ['Auto', 'Screen', 'Music', 'Colour']);
  assert.deepStrictEqual(await page.$$eval('#lamps .lamp', names()), ['Left', 'Right']);
  assert.deepStrictEqual(await page.$$eval('.round', names()), ['All lamps off', 'Settings']);
  assert.strictEqual(await page.getAttribute('#pairName', 'aria-label'), 'Name of this device');
  assert.ok((await page.$$eval('#modes button, #fx button, #levels button, .scene', names())).every(n => n.length > 0));
}
async function webSwitchNames() {
  const page = await app(); await page.tap('#gear');
  for (const n of ['Ping-pong', 'Album-art colours', 'Left lamp', 'Right lamp']) assert.strictEqual(await page.getByRole('switch', { name: n }).count(), 1, 'no switch named ' + n);
  assert.strictEqual(await page.locator('#colors button[aria-label="red"]').count(), 1, 'colours are called by number');
}
async function webThemes() {
  for (const [scheme, bg, fg] of [['dark', 'rgb(0, 0, 0)', 'rgb(255, 255, 255)'], ['light', 'rgb(242, 242, 247)', 'rgb(0, 0, 0)']]) {
    const page = await app({ scheme });
    assert.deepStrictEqual(await page.$eval('body', b => [getComputedStyle(b).backgroundColor, getComputedStyle(b).color]), [bg, fg]);
    await page.context().close();
  }
}
async function webInstall() {
  const page = await app();
  const m = await page.evaluate(async () => (await fetch(document.querySelector('link[rel=manifest]').href)).json());
  assert.deepStrictEqual([m.name, m.short_name, m.start_url, m.display], ['Lamp Sync', 'Lamp Sync', '/', 'standalone']);
  const size = await page.evaluate(src => new Promise((ok, no) => { const i = new Image(); i.onload = () => ok(i.width + 'x' + i.height); i.onerror = no; i.src = src; }), m.icons[0].src);
  assert.strictEqual(size, m.icons[0].sizes);
  assert.strictEqual(await page.getAttribute('meta[name=apple-mobile-web-app-capable]', 'content'), 'yes');
  assert.strictEqual(await page.getAttribute('link[rel=apple-touch-icon]', 'href'), '/icon.png');
}
const overflow = page => page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
async function webSmallScreen() {
  for (const width of [320, 375, 390]) {
    const page = await app({ width, height: 568 });
    assert.strictEqual(await overflow(page), 0, 'overflow at ' + width);
    await page.context().close();
  }
}
const tooSmall = (page, sel) => page.$$eval(sel, (els) => els.filter(e => e.offsetParent || e.closest('#choice')).map(e => { const r = e.getBoundingClientRect(); return [e.id || e.textContent.trim() || e.getAttribute('aria-label'), Math.round(r.width), Math.round(r.height)]; }).filter(x => x[1] < 44 || x[2] < 44));
async function webTouchSize() {
  const page = await app();
  assert.deepStrictEqual(await tooSmall(page, '#choice button, .round, .lamp, #more'), []);
  const small = await tooSmall(page, '#colors button, #levels button');
  await page.tap('#gear');
  setup(await page.locator('.sw').count() === 4, 'switches missing');
  assert.deepStrictEqual([...small, ...await tooSmall(page, '.sw, .pill, .scene, #done')], []);   // F-WEB-07
  await page.context().close();
  const narrow = await app({ width: 320 });
  assert.deepStrictEqual(await tooSmall(narrow, '#colors button'), []);
}
async function webRedrawKeepsFocus() {   // a poll, even one that changes things, must not replace the focused button
  const page = await app();
  await page.focus('#colors button[data-c="12"]');
  fake.state.lamps[0] = { ...fake.state.lamps[0], colour: '#ff8000', colourName: 'orange' };
  await page.waitForSelector('#colors button[data-c="12"][aria-pressed="true"]');
  assert.strictEqual(await page.evaluate(() => document.activeElement.dataset.c), '12');
}
async function webViewOnly() {   // a refused control says why without covering the app
  const page = await app();
  fake.viewOnly = true;
  await page.tap('#power');
  await page.waitForSelector('#missing.show:has-text("may look but not control")');
  assert.strictEqual(await page.isVisible('#lock'), false);
}
async function webTextSize() {   // text at 200% (the iPhone's Text Size moves the root size) must not push the page sideways
  for (const width of [320, 390]) {
    const page = await app({ width });
    await page.addStyleTag({ content: 'html{font-size:34px}' });
    assert.ok(parseFloat(await page.$eval('h1', e => getComputedStyle(e).fontSize)) > 60, 'text did not grow');
    assert.strictEqual(await overflow(page), 0, 'lamps page at ' + width);
    await page.tap('#gear');
    assert.strictEqual(await overflow(page), 0, 'settings at ' + width);
    await page.context().close();
  }
}

// ---------- the board's own page ----------
async function pageControls() {
  const page = await lampsPage();
  const one = async (act, want) => assert.deepStrictEqual(await sent(act, cmds), [want]);
  await one(() => page.tap('.pw >> nth=0'), '/cmd?lamp=a&power=0');
  for (const m of ['sync', 'colour', 'rainbow', 'party', 'fx']) await one(() => page.tap(`#modes button >> nth=${['sync', 'colour', 'rainbow', 'party', 'fx'].indexOf(m)}`), '/cmd?mode=' + m);
  await one(() => page.tap('#grid button >> nth=2'), '/cmd?lamp=both&c=12');
  await page.tap('.lamp >> nth=1');
  assert.strictEqual(await page.textContent('#target'), '· Right');
  await one(() => page.tap('#grid button >> nth=15'), '/cmd?lamp=b&c=7');
  await one(() => page.tap('#bright button >> nth=4'), '/cmd?lamp=b&lvl=4');
  await page.tap('.lamp >> nth=1');
  await one(() => page.tap('#bright button >> nth=0'), '/cmd?lamp=both&lvl=0');
  await one(() => page.tap('#fx button >> nth=1'), '/cmd?fx=15');
  assert.strictEqual(await page.isVisible('#speedBox'), false);
  fake.board.mode = 'party'; await page.waitForSelector('#speedBox', { state: 'visible' });
  await one(() => page.fill('#speed', '7'), '/cmd?speed=7');
  await page.tap('summary >> nth=0');
  await one(() => page.selectOption('#steps', '8'), '/cmd?steps=8');
  await one(() => page.tap('text=Recalibrate'), '/cmd?calib=1');
  assert.strictEqual(await page.locator('#grid button').count(), 16);
  assert.deepStrictEqual(page.errors, []);
}
async function pageWifi() {
  fake.board.setup = true; fake.nets = [{ ssid: 'Home "2.4"', rssi: -40, lock: true }, { ssid: 'Cafe', rssi: -80, lock: false }];
  const page = await lampsPage();
  await page.waitForSelector('.net');
  assert.ok(await page.isVisible('#setupBox'));
  assert.strictEqual(await page.locator('.net').count(), 2);
  assert.strictEqual(count('/scan'), 1);
  await page.tap('.net >> nth=0');
  assert.strictEqual(await page.inputValue('#wssid'), 'Home "2.4"');
  await page.fill('#wpass', 'not a real password'); await page.tap('#wf button');
  await page.waitForSelector('#wmsg:has-text("The board restarts now")', { timeout: 5000 });
  const post = fake.seen.filter(r => r.path === '/wifi');
  assert.strictEqual(post.length, 1); assert.strictEqual(post[0].method, 'POST');
  assert.deepStrictEqual([...new URLSearchParams(post[0].body)], [['ssid', 'Home "2.4"'], ['pass', 'not a real password']]);
  assert.ok(!fake.seen.some(r => r.url.includes('real')), 'password in a URL');
}
async function pageNamesEscaped() {
  const page = await lampsPage(), names = hostileNames();
  const bad = await page.evaluate(names => {
    const base = JSON.stringify(S), shape = () => document.querySelectorAll('#lamps *').length, bad = [];
    sel = 0; S = JSON.parse(base); render(); const normal = shape();
    names.forEach((n, i) => {
      S = JSON.parse(base); S.names = [n, n]; S.ssid = n; render();
      const ssid = n || 'not set';
      if (shape() !== normal || document.querySelector('#lamps .name').textContent !== n || document.querySelector('#target').textContent !== '· ' + n
        || document.querySelector('#ssid').textContent !== ssid || document.querySelector('#ssid').children.length) bad.push(i);
    });
    return bad;
  }, names);
  assert.deepStrictEqual(bad, [], `seed ${SEED}: iteration ${bad[0]}: ${JSON.stringify(names[bad[0]])}`);
  await page.tap('#wifiBox summary'); await sleep(200);
  for (let i = 0; i < ITERATIONS; i += 50) {   // the same names as network names in the scan list, 50 per scan
    fake.nets = names.slice(i, i + 50).map(ssid => ({ ssid, rssi: -50, lock: false }));
    await page.evaluate(() => scan());
    const got = await page.$$eval('.net', b => b.map(x => [x.dataset.s, x.children.length]));
    assert.deepStrictEqual(got, names.slice(i, i + 50).map(n => [n.replace(/\r/g, ''), 1]), `seed ${SEED}: networks from iteration ${i}`);
  }
  await sleep(300);
  assert.strictEqual(await page.evaluate(() => window.__pwn), undefined);
}
async function pageLockedSetup() {   // a claimed board in hotspot mode: /state without a key answers only id, v, locked
  // answer what lamp_hub.ino handleState() would: does it let a keyless caller read the state in hotspot mode?
  const handler = /void handleState\(\) \{([\s\S]*?)\n\}/.exec(read('firmware/lamp_hub/lamp_hub.ino').toString());
  setup(handler && handler[1].includes('acc.allows'), 'handleState not found');
  fake.board = handler[1].includes('setupMode') ? { ...boardState(), setup: true, locked: true } : { id: 'F958', v: 3, locked: true };
  const page = await open(boardUrl); await sleep(600);
  setup(count('/state') > 0, 'the page never asked for state');
  const banner = await page.isVisible('#setupBox'), form = await page.isVisible('#wssid');
  await knownGap('F-PAG-01', async () => assert.ok(banner || form, 'no setup banner and the WiFi form stays closed'));
}
async function pageLockedWhileOpen() {
  const page = await lampsPage();
  fake.board = { id: 'F958', v: 3, locked: true }; await sleep(1800);
  const said = await page.evaluate(() => document.body.innerText);
  await knownGap('F-PAG-02', async () => assert.match(said, /locked/i, 'old lamps still on screen, nothing says the board is locked'));
}
async function pagePolling() {
  const page = await lampsPage(); fake.seen.length = 0;
  await sleep(6100);
  const n = count('/state'); assert.ok(n >= 3 && n <= 5, `${n} polls in 6.1 s`);
  await page.evaluate(() => window.__hidden = true); await sleep(100); fake.seen.length = 0;
  await sleep(3200);
  const hidden = count('/state');
  await knownGap('F-PAG-03', async () => assert.strictEqual(hidden, 0, `${hidden} polls in 3.2 s while hidden`));
}
async function pageNames() {
  const page = await lampsPage();
  const unnamed = await page.$$eval('#grid button', b => b.filter(x => !(x.getAttribute('aria-label') || x.title || x.textContent.trim())).length);
  const cards = await page.$$eval('.lamp', c => c.filter(x => x.tabIndex < 0).length);
  await knownGap('F-PAG-04', async () => assert.deepStrictEqual([unnamed, cards], [0, 0], `${unnamed} colour buttons have no name, ${cards} lamp cards cannot be focused`));
}
async function pageSmallScreen() {
  for (const width of [375, 390]) {
    const page = await lampsPage({ width });
    assert.strictEqual(await overflow(page), 0, 'overflow at ' + width);
    assert.strictEqual(await page.$eval('body', x => getComputedStyle(x).backgroundColor), 'rgb(11, 13, 18)');
    await page.context().close();
  }
}
async function pageNarrow() {   // a 320 px phone, or a lamp set to 10 brightness steps
  let page = await lampsPage({ width: 320 }); const narrow = await overflow(page); await page.context().close();
  fake.board.steps = 10; page = await lampsPage({ width: 390 }); const steps = await overflow(page);
  await knownGap('F-PAG-05', async () => assert.deepStrictEqual([narrow, steps], [0, 0], `page is ${narrow}px too wide at 320 and ${steps}px at 390 with 10 steps`));
}
async function pageTouchSize() {
  const page = await lampsPage();
  const small = await tooSmall(page, '#grid button, .pw, #bright button, #modes button, #fx button, summary');
  await knownGap('F-PAG-06', async () => assert.deepStrictEqual(small, [], small.length + ' controls under 44x44'));
}

// Groundwork, never an AssertionError: a broken setup must fail the case, not count as the bug.
const setup = (ok, what) => { if (!ok) throw new Error('setup: ' + what); };
// Passes while the wanted assertion still fails; fails once it stops failing. Other errors are broken tests and go through.
const fixedGap = wanted => wanted();   // was a gap, now a normal check
async function knownGap(finding, wanted) {
  try { await wanted(); } catch (e) { if (e instanceof assert.AssertionError) return; throw e; }
  throw new assert.AssertionError({ message: finding + ' looks fixed: remove knownGap and keep its body as a normal test' });
}

const cases = [webPages, webLampControls, webScenes, webSyncSwitches, webSafeQuery, webPairing, webPairCodeStays, webPairRefused, webAccessRemoved, webAccessRefused,
  webAccessRestored, webOffline, webPolling, webOneLamp, webOneLampTarget, webSteps, webMovie, webNamesEscaped, webNameCannotStealToken, webNames, webSwitchNames, webThemes, webOutsideColour,
  webInstall, webSmallScreen, webTouchSize, webRedrawKeepsFocus, webViewOnly, webTextSize, pageControls, pageWifi, pageNamesEscaped, pageLockedSetup, pageLockedWhileOpen, pagePolling, pageNames, pageSmallScreen, pageNarrow, pageTouchSize];

(async () => {
  const only = process.argv[2], run = only ? cases.filter(c => c.name === only) : cases;
  if (!run.length) { console.log('FAIL no case named ' + only); process.exit(1); }
  const a = await serve(pc), b = await serve(board);
  pcUrl = `http://127.0.0.1:${a.address().port}/`; boardUrl = `http://127.0.0.1:${b.address().port}/`;
  browser = await chromium.launch();
  let failed = 0;
  for (const c of run) {
    reset();
    try { await c(); console.log('ok ' + c.name); }
    catch (e) { failed++; console.log(`FAIL ${c.name} ${e.message.split('\n').slice(0, 6).join(' ')}`); }
    for (const x of browser.contexts()) await x.close();
  }
  await browser.close(); a.close(); b.close();
  console.log(`${run.length - failed} passed, ${failed} failed`);
  process.exit(failed ? 1 : 0);
})();

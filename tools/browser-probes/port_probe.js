// Can the dedicated workers of a tab read experts for an engine in a SharedWorker? 8 workers with sync access handles, each with a MessagePort of its own to the SharedWorker; the bytes come as transferred ArrayBuffers.
// Beside it, blob slices in the same SharedWorker. Files in the system's cache. node port_probe.js <playwright> <profile>
const { chromium } = require(process.argv[2]), http = require('http');
const FILES = 64, SIZE = 2 ** 24, R = 471040, COUNTS = [3, 15, 40];
const reader = `const a = {}; let size, R;
  const take = async e => { const { open, at, id } = e.data;
    if (open) { size = e.data.size; R = e.data.R; const dir = await navigator.storage.getDirectory(); for (const f of open) a[f] = await (await dir.getFileHandle('port' + f)).createSyncAccessHandle({ mode: 'read-only' }); e.data.port.onmessage = m => serve(m, e.data.port); postMessage(1); return; } };
  const serve = (m, port) => { const { at, id, old } = m.data, t = performance.now(), out = old ? new Uint8Array(old, 0, at.length * R) : new Uint8Array(at.length * R); at.forEach((o, i) => { const n = a[Math.floor(o / size)].read(out.subarray(i * R, i * R + R), { at: o % size }); if (n !== R) throw new Error('short read'); }); port.postMessage({ id, out, took: performance.now() - t }, [out.buffer]); };
  onmessage = take;`;
const shared = `onconnect = e => { const p = e.ports[0]; p.onmessage = async m => { try { p.postMessage(await run(m.data)); } catch (x) { p.postMessage({ failed: String(x) }); } }; };
  const mid = l => { const s = [...l].sort((a, b) => a - b); return s[s.length >> 1].toFixed(1) + ' (' + s[0].toFixed(1) + ' to ' + s[s.length - 1].toFixed(1) + ')'; };
  let ids = 0, took = 0; const waits = new Map();
  const sum = b => { let s = 0; for (let i = 0; i < b.length; i += 4093) s = (s * 31 + b[i]) >>> 0; return s; };
  async function run({ ports, FILES, SIZE, R, COUNTS }) {
    for (const p of ports) p.onmessage = m => { took = Math.max(took, m.data.took); waits.get(m.data.id)(m.data.out); waits.delete(m.data.id); };
    const dir = await navigator.storage.getDirectory(), fs = []; for (let i = 0; i < FILES; i++) fs.push(await (await dir.getFileHandle('port' + i)).getFile());
    const blob = new Blob(fs), out = {};
    for (const n of COUNTS) { for (const again of [false, true]) { const read = [], copied = [], slices = [], inside = [], pool = ports.map(() => []); for (let r = 0; r < 21; r++) { took = 0;
      const at = Array.from({ length: n }, () => Math.floor(Math.random() * FILES) * SIZE + Math.floor(Math.random() * (SIZE - R)));
      let t = performance.now(); const place = [];
      const got = await Promise.all(ports.map((p, k) => { const own = []; at.forEach((o, i) => { if (Math.floor(o / SIZE) % ports.length == k) own.push(i); }); place.push(own); if (!own.length) return null; const id = ++ids; return new Promise(ok => { waits.set(id, ok); const old = again ? pool[k].pop() ?? new ArrayBuffer(40 * R) : undefined; p.postMessage({ id, at: own.map(i => at[i]), old }, old ? [old] : []); }); }));
      const a = performance.now() - t, all = new Uint8Array(n * R); got.forEach((b, k) => { if (b) place[k].forEach((i, j) => all.set(b.subarray(j * R, j * R + R), i * R)); }); const b = performance.now() - t;
      t = performance.now(); const other = new Uint8Array(n * R); for (let k = 0; k < n; k += 32) await Promise.all(at.slice(k, k + 32).map(async (o, i) => other.set(new Uint8Array(await blob.slice(o, o + R).arrayBuffer()), (k + i) * R))); const c = performance.now() - t;
      if (sum(all) !== sum(other)) throw new Error('other bytes'); if (again) got.forEach((b, k) => { if (b) pool[k].push(b.buffer); }); if (r) { inside.push(took); read.push(a); copied.push(b); slices.push(c); } }
      out[n + ' ranges, ' + (again ? 'buffers used again' : 'new buffers') + ', ms: slowest worker alone / through the ports / and copied together / slices'] = mid(inside) + ' / ' + mid(read) + ' / ' + mid(copied) + ' / ' + mid(slices); } }
    return out; }`;
(async () => {
  const head = { 'Cross-Origin-Opener-Policy': 'same-origin', 'Cross-Origin-Embedder-Policy': 'require-corp' };
  const srv = http.createServer((q, r) => { const js = { '/shared.js': shared, '/reader.js': reader }[q.url]; r.writeHead(200, { ...head, 'Content-Type': js ? 'text/javascript' : 'text/html' }); r.end(js ?? '<title>probe</title>'); }).listen(5395, '127.0.0.1');
  const c = await chromium.launchPersistentContext(process.argv[3], { channel: 'chrome', headless: true }), p = await c.newPage(); await p.goto('http://127.0.0.1:5395/');
  try {
    await p.evaluate(async ([FILES, SIZE]) => { const dir = await navigator.storage.getDirectory(), b = new Uint8Array(SIZE); for (let f = 0; f < FILES; f++) { for (let i = 0; i < b.length; i += 65536) crypto.getRandomValues(b.subarray(i, i + 65536)); const w = await (await dir.getFileHandle('port' + f, { create: true })).createWritable(); await w.write(b); await w.close(); } }, [FILES, SIZE]);
    await p.evaluate(async ([FILES, SIZE, R]) => { window.ports = []; window.readers = []; for (let k = 0; k < 8; k++) { const w = new Worker('/reader.js'), ch = new MessageChannel(); await new Promise((ok, no) => { w.onmessage = ok; w.onerror = e => no(new Error(e.message)); w.postMessage({ open: Array.from({ length: FILES }, (_, f) => f).filter(f => f % 8 == k), size: SIZE, R, port: ch.port1 }, [ch.port1]); }); readers.push(w); ports.push(ch.port2); } }, [FILES, SIZE, R]);
    const twice = await p.evaluate(a => new Promise(ok => { const s = new SharedWorker('/shared.js'); s.port.onmessage = m => ok(m.data); s.port.postMessage({ ports: window.ports, ...a }, window.ports); }), { FILES, SIZE, R, COUNTS: [...COUNTS] });
    console.log(JSON.stringify(twice, null, 1));
  } finally {
    await p.evaluate(async FILES => { for (const w of window.readers ?? []) w.terminate(); await new Promise(r => setTimeout(r, 300)); const dir = await navigator.storage.getDirectory(); for (let f = 0; f < FILES; f++) await dir.removeEntry('port' + f).catch(() => 0); }, FILES).catch(() => 0);
    await c.close(); srv.close(); }
})().catch(e => { console.log('FAILED', e.message.slice(0, 400)); process.exit(1); });

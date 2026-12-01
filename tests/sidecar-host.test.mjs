import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp, mkdir, readFile, rm, access, writeFile } from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { createLineReader } from '../sidecar/protocol.mjs';

const host = path.join(import.meta.dirname, '..', 'sidecar', 'host.mjs');
const TIMEOUT = 20000;

async function startHost(t, { args = [], seed } = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'sidecar-host-'));
  const dataDir = path.join(dir, 'data'), downloadDir = path.join(dir, 'dl');
  await seed?.(dir, dataDir);
  const child = spawn(process.execPath, [host, '--data-dir', dataDir, '--download-dir', downloadDir, '--app-exe', process.execPath, '--bridge-port', '0', ...args],
    { stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, APPDATA: path.join(dir, 'appdata'), LOCALAPPDATA: path.join(dir, 'localappdata') } });
  const lines = [], invalid = [], waiters = [];
  const read = createLineReader(message => { lines.push(message); waiters.forEach(check => check()); }, error => invalid.push(error));
  let raw = '';
  child.stdout.on('data', chunk => { raw += chunk; read(chunk); });
  child.stderr.resume();
  const exited = new Promise(resolve => child.once('exit', resolve));
  t.after(async () => { child.kill(); await exited; await rm(dir, { recursive: true, force: true }); });
  const waitFor = predicate => new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('timed out waiting for message')), 10000);
    const check = () => { const found = lines.find(predicate); if (found) { clearTimeout(timer); resolve(found); } };
    waiters.push(check); check();
  });
  let nextId = 1;
  const request = (method, params = null) => { const id = nextId++; child.stdin.write(`${JSON.stringify({ id, method, params })}\n`); return waitFor(m => m.id === id); };
  return { child, dir, dataDir, exited, lines, invalid, waitFor, request, raw: () => raw };
}

const serve = (t, body) => new Promise(resolve => {
  const server = http.createServer((req, res) => { res.writeHead(200, { 'Content-Length': body.length, 'Content-Type': 'application/octet-stream' }); res.end(body); });
  t.after(() => new Promise(done => { server.close(done); server.closeAllConnections(); }));
  server.listen(0, '127.0.0.1', () => resolve(`http://127.0.0.1:${server.address().port}/f.bin`));
});

test('host emits ready, answers snapshot, and rejects shell actions', { timeout: TIMEOUT }, async t => {
  const h = await startHost(t);
  await h.waitFor(m => m.event === 'ready');
  assert.equal(h.lines[0].event, 'ready');
  const { result } = await h.request('snapshot');
  assert.deepEqual(result.downloads, []);
  assert.equal(result.settings.maxConcurrent, 3);
  assert.ok(Number.isInteger(result.integration.port) && result.integration.port > 0);
  assert.equal((await h.request('action', { id: 'x', action: 'open' })).error.message, 'This action is handled by the desktop app.');
  assert.equal((await h.request('nope')).error.message, 'Unknown method: nope');
});

const history = id => JSON.stringify({ version: 1, downloads: [{ id, url: 'http://127.0.0.1:1/f.bin', filename: `${id}.bin`, status: 'complete' }] });
const seedLegacy = async dir => {
  const legacy = path.join(dir, 'appdata', 'Awesome Downloader');
  await mkdir(legacy, { recursive: true });
  await writeFile(path.join(legacy, 'downloads.json'), history('legacy'));
};
const ids = async h => { await h.waitFor(m => m.event === 'ready'); return (await h.request('snapshot')).result.downloads.map(d => d.id); };

test('legacy history is ignored without --import-legacy-history', { timeout: TIMEOUT }, async t => {
  assert.deepEqual(await ids(await startHost(t, { seed: seedLegacy })), []);
});

test('legacy history is imported with --import-legacy-history', { timeout: TIMEOUT }, async t => {
  assert.deepEqual(await ids(await startHost(t, { args: ['--import-legacy-history'], seed: seedLegacy })), ['legacy']);
});

test('legacy history never overwrites existing history', { timeout: TIMEOUT }, async t => {
  const h = await startHost(t, { args: ['--import-legacy-history'], seed: async (dir, dataDir) => {
    await seedLegacy(dir);
    await mkdir(dataDir, { recursive: true });
    await writeFile(path.join(dataDir, 'downloads.json'), history('current'));
  } });
  assert.deepEqual(await ids(h), ['current']);
});

test('bridge downloads wait for uiReady, then emit openProgress', { timeout: TIMEOUT }, async t => {
  const h = await startHost(t);
  await h.waitFor(m => m.event === 'ready');
  const url = await serve(t, Buffer.alloc(1024, 1));
  const { port, token } = JSON.parse(await readFile(path.join(h.dataDir, 'bridge.json'), 'utf8'));
  let status = null, body = null;
  const posted = fetch(`http://127.0.0.1:${port}/downloads`, { method: 'POST', headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' }, body: JSON.stringify({ url, startNow: true }) })
    .then(async response => { status = response.status; body = await response.json(); });
  await new Promise(resolve => setTimeout(resolve, 500));
  assert.equal(status, null);
  await h.request('uiReady');
  await posted;
  assert.equal(status, 201);
  const id = body.ids[0];
  assert.ok(id);
  await h.waitFor(m => m.event === 'openProgress' && m.data.id === id);
});

test('download completes, every stdout line is protocol JSON', { timeout: TIMEOUT }, async t => {
  const h = await startHost(t);
  await h.waitFor(m => m.event === 'ready');
  const url = await serve(t, Buffer.alloc(64 * 1024, 7));
  const { result: ids } = await h.request('add', { url, startNow: true });
  const done = await h.waitFor(m => m.event === 'complete' && m.data.id === ids[0]);
  assert.ok(done.data.path && done.data.filename);
  assert.equal(h.invalid.length, 0);
  for (const line of h.raw().split('\n').filter(Boolean)) JSON.parse(line);
});

test('closing stdin shuts down and removes bridge.json', { timeout: TIMEOUT }, async t => {
  const h = await startHost(t);
  await h.waitFor(m => m.event === 'ready');
  await access(path.join(h.dataDir, 'bridge.json'));
  h.child.stdin.end();
  assert.equal(await h.exited, 0);
  await assert.rejects(access(path.join(h.dataDir, 'bridge.json')));
});

test('stdin EOF with a pending bridge download still exits and rejects it', { timeout: TIMEOUT }, async t => {
  const h = await startHost(t);
  await h.waitFor(m => m.event === 'ready');
  const url = await serve(t, Buffer.alloc(1024, 1));
  const { port, token } = JSON.parse(await readFile(path.join(h.dataDir, 'bridge.json'), 'utf8'));
  const settled = fetch(`http://127.0.0.1:${port}/downloads`, { method: 'POST', headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' }, body: JSON.stringify({ url, startNow: true }) })
    .then(response => response.status, () => 'connection-error').catch(() => 'connection-error');
  await new Promise(resolve => setTimeout(resolve, 300));
  h.child.stdin.end();
  const code = await Promise.race([h.exited, new Promise(resolve => setTimeout(resolve, 7000, 'timeout'))]);
  assert.equal(code, 0);
  const outcome = await settled;
  assert.ok(outcome === 'connection-error' || outcome >= 400, `unexpected outcome ${outcome}`);
  assert.equal(h.lines.some(m => m.event === 'openProgress'), false);
});

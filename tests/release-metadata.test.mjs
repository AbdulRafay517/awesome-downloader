import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { execFile } from 'node:child_process';
import { promises as fs } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const run = promisify(execFile);
const script = fileURLToPath(new URL('../scripts/release-metadata.mjs', import.meta.url));

test('release metadata matches electron-updater latest.yml and SHA256SUMS formats', async t => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'awesome-release-metadata-'));
  t.after(() => fs.rm(dir, { recursive: true, force: true }));
  const bytes = Buffer.from([1, 2, 3]);
  const exe = path.join(dir, 'Awesome-Downloader-Setup.exe');
  await fs.writeFile(exe, bytes);
  await run(process.execPath, [script, exe, '9.9.9']);

  const sha512 = createHash('sha512').update(bytes).digest('base64');
  const latest = await fs.readFile(path.join(dir, 'latest.yml'), 'utf8');
  assert.match(latest, /^version: 9\.9\.9$/m);
  assert.match(latest, /^path: Awesome-Downloader-Setup\.exe$/m);
  assert.match(latest, /^files:\n  - url: Awesome-Downloader-Setup\.exe\n    sha512: (\S+)\n    size: 3$/m);
  assert.equal(latest.match(/^ {4}sha512: (\S+)$/m)[1], sha512);
  assert.equal(latest.match(/^sha512: (\S+)$/m)[1], sha512);
  const releaseDate = latest.match(/^releaseDate: '([^']+)'$/m)[1];
  assert.equal(new Date(releaseDate).toISOString(), releaseDate);

  const sha256 = createHash('sha256').update(bytes).digest('hex');
  assert.equal(await fs.readFile(path.join(dir, 'SHA256SUMS.txt'), 'utf8'), `${sha256}  Awesome-Downloader-Setup.exe\n`);
});

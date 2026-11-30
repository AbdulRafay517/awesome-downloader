import { createHash } from 'node:crypto';
import { readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';

const [exe, version] = process.argv.slice(2);
if (!exe || !version) {
  console.error('usage: node scripts/release-metadata.mjs <setupExePath> <version>');
  process.exit(2);
}
const bytes = await readFile(exe);
const name = path.basename(exe);
const sha512 = createHash('sha512').update(bytes).digest('base64');
const sha256 = createHash('sha256').update(bytes).digest('hex');
const dir = path.dirname(exe);
// electron-updater's latest.yml; releaseDate is quoted so YAML keeps it a string.
await writeFile(path.join(dir, 'latest.yml'), `version: ${version}
files:
  - url: ${name}
    sha512: ${sha512}
    size: ${bytes.length}
path: ${name}
sha512: ${sha512}
releaseDate: '${new Date().toISOString()}'
`);
await writeFile(path.join(dir, 'SHA256SUMS.txt'), `${sha256}  ${name}\n`);

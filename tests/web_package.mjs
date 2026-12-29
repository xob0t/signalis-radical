import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const [, , web, output] = process.argv;
const { readInputs, save } = await import(pathToFileURL(join(web, 'package.js')));
const config = JSON.parse(await readFile(join(web, 'base/base-manifest.json')));
const items = config.required.map(name => ({name, size: 1, sha256: '0'.repeat(64)}));
function read(list) {
  const files = new Map(list.map(({name}) => [name, new Blob(['x'])]));
  const manifest = {format: 1, titleId: config.title_id, build: config.game.builds[0].name, files: list};
  files.set('signalis.json', new Blob([JSON.stringify(manifest)]));
  return readInputs(files, config);
}
await assert.rejects(read(items.slice(1)), /Missing input/);
await assert.rejects(read([...items, items[0]]), /Duplicate/);
await assert.rejects(read([...items, {...items[0], name: 'vpk/data/../file'}]), /Unsafe/);
const { entries, cpp } = await read(items);
assert(cpp.has('generated.cpp'));
const chunks = [];
const handle = {createWritable: async () => ({
  write: b => chunks.push(b),
  close: () => writeFile(output, Buffer.concat(chunks)),
})};
await save(handle, Uint8Array.of(1), entries, () => {});

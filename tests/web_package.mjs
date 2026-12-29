import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const [, , web, output] = process.argv;
const { gameEntries, save } = await import(pathToFileURL(join(web, 'package.js')));
const game = new Map();
const banks = ['Ambience', 'DET', 'Enemy', 'LAB', 'Master', 'Master.strings', 'MED',
  'Music', 'PEN', 'Radio', 'RES', 'ROT', 'UI', 'Weapons', 'World'];
for (const file of ['Resources/unity default resources', ...banks.map(bank => 'StreamingAssets/' + bank + '.bank')]) {
  game.set('SIGNALIS_Data/' + file, new Blob(['data']));
}
assert.throws(() => gameEntries(game), /Missing game file/);
game.set('SIGNALIS_Data/data.unity3d', new Blob(['bundle']));
game.set('SIGNALIS_Data/StreamingAssets/other.bank', new Blob(['extra']));
game.set('GameAssembly.dll', new Blob(['binary']));
const entries = gameEntries(game);
assert.equal(entries.size, 17);
assert.equal(entries.get('data/data.unity3d'), game.get('SIGNALIS_Data/data.unity3d'));
assert(!entries.has('data/StreamingAssets/other.bank'));
entries.set('sce_sys/param.sfo', Uint8Array.of(1));
entries.set('radical-game.txt', Uint8Array.of(2));
const chunks = [];
const handle = {createWritable: async () => ({
  write: b => chunks.push(b),
  close: () => writeFile(output, Buffer.concat(chunks)),
})};
await save(handle, Uint8Array.of(1), entries, fraction => assert(fraction >= 0 && fraction <= 1));

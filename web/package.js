import { compileSources, inWorker, writePackage } from './browser_build.js';
import { verifyArtifactBytes } from './aot_tar.js';
import { downloadBytes } from './worker_helpers.js';

// The original files that must be streamed into the VPK, in addition to
// the executable and the generated asset catalogs.
export function gameEntries(files) {
  const entries = new Map();
  const banks = ['Ambience', 'DET', 'Enemy', 'LAB', 'Master', 'Master.strings', 'MED',
    'Music', 'PEN', 'Radio', 'RES', 'ROT', 'UI', 'Weapons', 'World'];
  for (const name of ['data.unity3d', 'Resources/unity default resources',
    ...banks.map(bank => 'StreamingAssets/' + bank + '.bank')]) {
    const file = files.get('SIGNALIS_Data/' + name);
    if (!file?.size) throw new Error('Missing game file SIGNALIS_Data/' + name);
    entries.set('data/' + name, file);
  }
  return entries;
}

export async function buildPackage(files, build, config, {onStep, onLine}) {
  const entries = gameEntries(files);
  const specs = new Map(config.files.map(item => [item.path, item]));
  async function read(path) {
    const spec = specs.get(path);
    if (!spec) throw new Error('Missing builder file ' + path);
    return verifyArtifactBytes(await downloadBytes('base/' + path), spec, path);
  }

  // Split the three largest groups across workers on desktop hardware.
  // The final worker handles every remaining non-BCL assembly.
  const parallel = navigator.deviceMemory >= 8 && navigator.hardwareConcurrency >= 8;
  const groups = parallel ? [['Assembly-CSharp'], ['Assembly-CSharp-firstpass', 'AstarPathfindingProject'],
    ['Rewired_Core']] : [];
  const progress = Array(groups.length + 1).fill(0);
  let assetsProgress = 0;
  const report = text => onStep(0.16 * assetsProgress +
    0.34 * progress.reduce((a, b) => a + b) / progress.length, text);
  const workers = new Set();
  function run(script, fn, args, step) {
    return inWorker(script, { onLine, onStep: step, onStart: worker => workers.add(worker) },
      client => client.call(fn, args));
  }
  async function recover(names, i) {
    const {assemblies} = await run('./signalis.mjs', 'recover', [config,
      files.get(config.game.binary), files.get(config.game.metadata), names, i === groups.length],
      (fraction, text) => {
        progress[i] = fraction;
        const group = i === groups.length ? 'Other assemblies' : names[0];
        report((parallel ? group : 'Game code') + ' - ' + text);
      });
    progress[i] = 1;
    report('Recovered ' + assemblies.size + ' assemblies');
    return assemblies;
  }
  const convert = () => run('./assets.js', 'convert', [files, config, build.name], (fraction, text) => {
    assetsProgress = fraction;
    report(fraction === 1 ? 'Textures converted. Recovering game code' : text);
  });
  try {
    report('Analyzing game code');
    const recovery = Promise.all([...groups, groups.flat()].map(recover));
    const [parts, assets] = parallel ? await Promise.all([recovery, convert()]) : [await recovery, await convert()];
    for (const [name, data] of assets.entries) entries.set(name, data);
    onStep(0.5, 'Applying game repairs');
    const assemblies = new Map(parts.flatMap(part => [...part]));
    const sources = await run('./signalis.mjs', 'translate', [config, assemblies, assets.calls, assets.classes],
      (fraction, text) => onStep(0.5 + fraction * 0.28, text));
    onStep(0.78, 'Loading Vita compiler');
    const [headersGz, sdkGz, llvmGz, vecWasm] = await Promise.all(
      ['headers.tar.gz', 'sdk.tar.gz', 'llvm.wasm.gz', 'vita-elf-create.wasm'].map(name => read('aot/' + name)));
    const {ebootBytes} = await compileSources('./compile.js', {
      onLine, onStep: (fraction, text) => onStep(0.78 + 0.38 * Math.max(0, fraction - 0.45), text),
    }, { ...sources, headersGz, sdkGz, llvmGz, vecWasm, llvmUncomp: config.aot_toolchain.llvm_uncompressed });
    if (!ebootBytes?.byteLength) throw new Error('Compiler returned an empty executable.');
    for (const path of specs.keys()) {
      if (path.startsWith('vpk/')) entries.set(path.slice(4), await read(path));
    }
    return {exe: new Uint8Array(ebootBytes), entries};
  } finally {
    for (const worker of workers) worker.terminate();
  }
}

export async function save(target, eboot, entries, report) {
  const files = [['eboot.bin', eboot], ...entries];
  const total = files.reduce((sum, [, file]) => sum + (file.size ?? file.byteLength), 0);
  let done = 0;
  return writePackage(target, files, {
    onEntry(name, index) {
      report(done / total, 'Adding ' + name);
      done += files[index][1].byteLength ?? 0;
    },
    onChunk(name, phase, n) {
      done += n / 2; // The shared writer reads each Blob for CRC and again for output.
      report(done / total, (phase === 'hash' ? 'Checking ' : 'Writing ') + name);
    },
    onFinish() { report(1, 'Finishing VPK'); },
  });
}

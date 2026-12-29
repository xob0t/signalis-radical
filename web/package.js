import { compileSources, writePackage } from './browser_build.js';
import { verifyArtifactBytes } from './aot_tar.js';
import { downloadBytes } from './worker_helpers.js';
import { validateEntryName } from './zip_stream.js';

export async function readInputs(files, config) {
  const index = files.get('signalis.json');
  if (!index) throw new Error('Select the web-input folder created by port.py web --prepare.');
  const manifest = JSON.parse(await index.text());
  if (manifest.format !== 1 || manifest.titleId !== config.title_id ||
      !config.game.builds.some(b => b.name === manifest.build) || !Array.isArray(manifest.files)) {
    throw new Error('Unsupported SIGNALIS build. Run port.py web --prepare again.');
  }
  const cpp = new Map(), entries = new Map(), seen = new Set();
  for (const {name: path, size, sha256} of manifest.files) {
    validateEntryName(path);
    const file = files.get(path);
    if (!file || file.size !== size || size <= 0 || !/^[0-9a-f]{64}$/.test(sha256)) {
      throw new Error('Missing or changed input: ' + path);
    }
    if (seen.has(path.toLowerCase())) throw new Error('Duplicate input: ' + path);
    seen.add(path.toLowerCase());
    if (/^cpp\/generated(?:\.h|[\w-]*\.cpp)$/.test(path)) {
      cpp.set(path.slice(4), {file, size, sha256});
    } else if (/^vpk\/(cg\/|data\/|typetrees\/|sce_sys\/|cg-jobs\.bin$|radical-game\.txt$)/.test(path)) {
      entries.set(path.slice(4), file);
    } else {
      throw new Error('Unexpected input: ' + path);
    }
  }
  for (const name of config.required) {
    const group = name.startsWith('cpp/') ? cpp : entries;
    if (!group.has(name.slice(4))) throw new Error('Missing input: ' + name);
  }
  return {cpp, entries, build: manifest.build, version: manifest.version};
}

export async function compile(cpp, config, events) {
  const specs = new Map(config.files.map(item => [item.path, item]));
  async function tool(name) {
    const spec = specs.get('aot/' + name);
    if (!spec) throw new Error('Missing compiler artifact: ' + name);
    return verifyArtifactBytes(await downloadBytes('base/' + spec.path), spec, name);
  }
  const [headersGz, sdkGz, llvmGz, vecWasm] = await Promise.all(
    ['headers.tar.gz', 'sdk.tar.gz', 'llvm.wasm.gz', 'vita-elf-create.wasm'].map(tool));
  const cppFiles = new Map();
  for (const [name, spec] of cpp) {
    const bytes = new Uint8Array(await spec.file.arrayBuffer());
    cppFiles.set(name, await verifyArtifactBytes(bytes, spec, name));
    events.onStep(0.4 * cppFiles.size / cpp.size, 'Reading ' + name);
  }
  const generatedH = cppFiles.get('generated.h');
  cppFiles.delete('generated.h');
  const {ebootBytes} = await compileSources('./compile.js', events, {
    generatedH, cppFiles, headersGz, sdkGz, llvmGz, vecWasm,
    llvmUncomp: config.aot_toolchain.llvm_uncompressed,
  });
  if (!ebootBytes?.byteLength) throw new Error('Compiler returned an empty executable.');
  return new Uint8Array(ebootBytes);
}

export async function save(target, eboot, entries, report) {
  const total = [...entries.values()].reduce((sum, file) => sum + file.size, 0);
  let done = 0;
  return writePackage(target, [['eboot.bin', eboot], ...entries], {
    onChunk(name, phase, n) {
      done += n / 2; // The shared writer reads each Blob for CRC and again for output.
      report(done / total, (phase === 'hash' ? 'Checking ' : 'Writing ') + name);
    },
    onFinish() { report(1, 'Finishing VPK'); },
  });
}

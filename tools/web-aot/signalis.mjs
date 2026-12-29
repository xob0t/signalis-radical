import { loadDotnetAot } from './dotnet_aot.mjs';
import { bindWorkerApi, downloadBytes } from './worker_helpers.js';
import { unpackToolArchive } from './browser_compile.js';
import { verifyArtifactBytes } from './aot_tar.js';

const line = text => self.postMessage({ event: 'line', text });
const step = (fraction, text) => self.postMessage({ event: 'step', fraction, text });

async function load(config, invoke) {
  const specs = new Map(config.files.map(item => [item.path, item]));
  const read = async name => {
    const spec = specs.get('aot/' + name);
    if (!spec) throw new Error('Missing toolchain file ' + name);
    return verifyArtifactBytes(await downloadBytes('base/' + spec.path), spec, name);
  };
  const base = new URL('base/aot/_framework/', import.meta.url).href;
  const wasm = await loadDotnetAot(base, invoke, {
    frameworkJsNames: config.files.filter(f => /^aot\/_framework\/.*\.js$/.test(f.path))
      .map(f => f.path.split('/').pop()),
    verifyResource: name => read('_framework/' + name),
    onStdout(text) {
      if (text.startsWith('[') || text.startsWith('ERROR')) line(text);
      const progress = text.match(/Recovering method (\d+) of (\d+)/);
      if (progress) step(Number(progress[1]) / Number(progress[2]), text);
      if (text.startsWith('[5/5]')) step(0.1, 'Translating managed code to C++');
    },
    onStderr(text) {
      if (text && !text.includes('reflection target') && !text.trimStart().startsWith('fix:')) line(text);
    },
  });
  return { ...wasm, read };
}

async function recover(config, binary, metadata, names, exclude) {
  const { runtime, FS, read } = await load(config);
  const { SignalisExports } = await runtime.getAssemblyExports('dn2cpp.dll');
  const sig = 'unity-2020.3.49f1-windows-x64.sig';
  FS.mkdirTree('/in');
  FS.mkdirTree('/work');
  FS.writeFile('/in/GameAssembly.dll', new Uint8Array(await binary.arrayBuffer()));
  FS.writeFile('/in/global-metadata.dat', new Uint8Array(await metadata.arrayBuffer()));
  FS.writeFile('/in/' + sig, await read(sig));
  const rc = SignalisExports.Recover('/in', '/work', (exclude ? '!' : '') + names.join(','));
  if (rc) throw new Error('IL2CPP recovery failed (' + rc + ')');
  // Rewind also emits metadata shells for the other partitions. Keep just
  // the bodies this worker recovered, plus the BCL shells in the last group.
  const assemblies = new Map();
  for (const name of FS.readdir('/work/assemblies')) {
    if (name.endsWith('.dll') && names.includes(name.slice(0, -4)) !== exclude) {
      assemblies.set(name, FS.readFile('/work/assemblies/' + name));
    }
  }
  return { assemblies, transfer: [...assemblies.values()].map(b => b.buffer) };
}

async function translate(config, assemblies, calls, classes) {
  const { runPipeline, read } = await load(config, (ctx, inputs) => {
    const { exports, writeTree, inDir, workDir, outDir, persistentCallsPath, engineClassesPath } = ctx;
    writeTree(inDir + '/assemblies', assemblies);
    writeTree(inDir, inputs.sources);
    return { rc: exports.SignalisExports.Translate(inDir, workDir, outDir, persistentCallsPath, engineClassesPath) };
  });
  const sources = new Map([['steps.json', await read('steps.json')]]);
  for (const {path} of config.files) {
    if (path.startsWith('aot/compat/')) sources.set(path.slice(4), await read(path.slice(4)));
  }
  const bclDlls = await unpackToolArchive('bcl', await read('bcl-win-11.tar.gz'));
  const {generatedH, cppFiles} = runPipeline({
    bclDlls, sources, persistentCallsBytes: calls, engineClassesBytes: classes,
  });
  return { generatedH, cppFiles, transfer: [generatedH, ...cppFiles.values()].map(b => b.buffer) };
}

bindWorkerApi({ recover, translate });

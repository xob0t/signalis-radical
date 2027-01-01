import { loadPyodide } from 'https://cdn.jsdelivr.net/pyodide/v314.0.8/full/pyodide.mjs';
import { bindWorkerApi, downloadBytes } from './worker_helpers.js';
import { bufferWorkerReads, installPython, readBaseChecked, writeFsFile } from './py_runtime.js';
import { encode } from './dxt.js';

const step = (fraction, text) => self.postMessage({ event: 'step', fraction, text });
const line = text => self.postMessage({ event: 'line', text });

function mount(fs, path, blobs) {
  fs.mkdirTree(path);
  fs.mount(fs.filesystems.WORKERFS, { blobs }, path);
}

async function convert(files, config, build) {
  step(0, 'Loading asset tools');
  const py = await loadPyodide({ stdout: line, stderr: line });
  const fs = py.FS;
  bufferWorkerReads(fs.filesystems.WORKERFS);
  py.registerJsModule('radical_dxt', { encode });
  await py.loadPackage(['numpy', 'pillow', 'lz4', 'brotli', 'attrs', 'fsspec'], { messageCallback() {} });
  await installPython(py, url => downloadBytes(url));
  fs.mkdirTree('/out');
  mount(fs, '/game', [...files].map(([name, data]) => ({ name, data })));
  const inputs = config.files.filter(f => f.path === 'builtin-cg.json' || f.path.startsWith('vpk/cg/'));
  for (const spec of inputs) {
    const bytes = await readBaseChecked(rel => downloadBytes('base/' + rel), spec);
    writeFsFile(py, '/base/' + spec.path.replace(/^vpk\//, ''), bytes);
  }

  step(0.02, 'Unpacking the Unity bundle');
  const members = [];
  let parts = [];
  // Keep unpacked data in chunks outside Pyodide's 32-bit address space.
  // Chromium can discard large temporary Blobs when its blob quota fills.
  const ops = fs.filesystems.WORKERFS.stream_ops;
  const read = ops.read;
  ops.read = function (stream, buffer, offset, length, position) {
    const file = stream.node.contents;
    if (!file.parts) return read.call(this, stream, buffer, offset, length, position);
    let n = 0;
    while (n < length && position < file.size) {
      const chunk = file.parts[Math.floor(position / file.parts[0].length)];
      const start = position % file.parts[0].length;
      const bytes = chunk.subarray(start, start + length - n);
      buffer.set(bytes, offset + n);
      n += bytes.length;
      position += bytes.length;
    }
    return n;
  };
  py.globals.get('builder').unpack((name, slice) => {
    if (slice != null) {
      const view = slice.getBuffer('u8');
      try { parts.push(view.data.slice()); } finally { view.release(); }
    } else {
      members.push({ name, data: { parts, size: parts.reduce((n, b) => n + b.length, 0) } });
      parts = [];
      if (members.length % 5 === 0) step(0.05, 'Unpacked ' + members.length + ' Unity files');
    }
  });
  members.push({ name: 'Resources/unity default resources', data: files.get('SIGNALIS_Data/Resources/unity default resources') });
  mount(fs, '/data', members);
  step(0.1, 'Scanning Unity events and engine classes');
  py.runPython('builder.hints()');
  step(0.2, 'Preparing audio events');
  py.runPython('builder.audio()');
  step(0.3, 'Preparing first-launch shaders');
  py.runPython('builder.shaders()');
  step(0.5, 'Converting textures');
  py.globals.get('builder').textures(build, (f, text) => step(0.5 + f * 0.5, text));

  const entries = new Map();
  for (const name of ['cg-jobs.bin', 'data/StreamingAssets/events.json', 'data/radical-shaders.bin',
    'data/radical-first-use.txt', 'data/radical-textures.required',
    'data/radical-textures/manifest.bin', 'data/radical-textures/textures.bin']) {
    entries.set(name, fs.readFile('/out/' + name));
  }
  const calls = fs.readFile('/out/persistent-calls.tsv');
  const classes = fs.readFile('/out/engine-classes.txt');
  return { entries, calls, classes, transfer: [...entries.values(), calls, classes].map(b => b.buffer) };
}

bindWorkerApi({ convert });

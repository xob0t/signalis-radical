import { verifyInstall } from './verify.js';
import { compile, readInputs, save } from './package.js';

const el = Object.fromEntries([...document.querySelectorAll('[id]')].map(n => [n.id, n]));
const input = el['dir-input'];
const show = (heading, message, error = false) => {
  el.heading.textContent = heading;
  el.status.textContent = message;
  el.status.classList.toggle('err', error);
};
const report = (fraction, text) => {
  el.progress.hidden = false;
  el.progress.querySelector('progress').value = fraction;
  el.step.textContent = text;
  el.counter.textContent = Math.round(fraction * 100) + '%';
};

async function start() {
  if (!globalThis.crypto?.subtle || !window.showSaveFilePicker) {
    throw new Error('Open this page over HTTPS or localhost in desktop Chrome or Edge.');
  }
  const response = await fetch('base/base-manifest.json', {cache: 'no-cache'});
  if (!response.ok) throw new Error('Could not load the builder. Reload to try again.');
  const config = await response.json();
  el.build.textContent = config.game.builds.map(b => b.name).join(' or ');
  show('Build your VPK', 'Choose the web-input folder prepared on your PC.');
  el.drop.disabled = false;
  el.drop.onclick = () => input.click();
  input.onchange = async () => {
    if (!input.files.length) return;
    const selected = [...input.files];
    input.value = '';
    el.drop.disabled = true;
    el.save.hidden = el.progress.hidden = el['log-box'].hidden = true;
    el.save.onclick = null;
    el.log.textContent = el.version.textContent = '';
    try {
      const files = new Map(selected.map(f => [f.webkitRelativePath.split('/').slice(1).join('/'), f]));
      if (!files.has('signalis.json') && files.has(config.game.binary)) {
        const {build} = await verifyInstall(config.game, selected, text => show('Checking install', text));
        show('Game verified', build.name + ' matches. Run python -I port.py web --prepare and choose work/web-input.');
        return;
      }
      const {entries, cpp, version, build} = await readInputs(files, config);
      el.version.textContent = version;
      show('Building SIGNALIS', build + '. Keep this tab open.');
      report(0, 'Loading compiler');
      el['log-box'].hidden = false;
      const exe = await compile(cpp, config, {
        onStep: report,
        onLine: line => { el.log.textContent += line + '\n'; },
      });
      show('Ready to save', 'Save the complete VPK to your computer.');
      el.save.hidden = false;
      el.progress.hidden = true;
      el.save.onclick = async () => {
        el.drop.disabled = el.save.disabled = true;
        try {
          const handle = await window.showSaveFilePicker({suggestedName: 'SIGNALIS.vpk'});
          show('Saving VPK', 'Writing game files to disk.');
          await save(handle, exe, entries, report);
          show('VPK saved', 'Install ' + handle.name + ' with VitaShell.');
        } catch (error) {
          show('Ready to save', error.name === 'AbortError' ? 'Save cancelled.' : error.message,
            error.name !== 'AbortError');
        } finally {
          el.progress.hidden = true;
          el.drop.disabled = el.save.disabled = false;
        }
      };
    } catch (error) {
      el.progress.hidden = true;
      show('Build failed', error.message, true);
    } finally {
      el.drop.disabled = false;
    }
  };
}

start().catch(error => show('Build failed', error.message, true));

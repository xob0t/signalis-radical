import { verifyInstall } from './verify.js';
import { buildPackage, save } from './package.js';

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
  show('Build your VPK', 'Choose your SIGNALIS game folder.');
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
    let timer;
    try {
      const {files, build} = await verifyInstall(config.game, selected, text => show('Checking install', text));
      el.version.textContent = config.version;
      const startTime = Date.now();
      const elapsed = () => {
        const seconds = Math.floor((Date.now() - startTime) / 1000);
        const time = Math.floor(seconds / 60) + 'm ' + (seconds % 60) + 's';
        show('Building SIGNALIS', build.name + ' - ' + time + ' elapsed. Keep this tab open.');
      };
      elapsed();
      timer = setInterval(elapsed, 1000);
      el['log-box'].hidden = false;
      const {exe, entries} = await buildPackage(files, build, config, {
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
      clearInterval(timer);
      el.drop.disabled = false;
    }
  };
}

start().catch(error => show('Build failed', error.message, true));

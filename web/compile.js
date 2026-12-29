import { bindWorkerApi } from './worker_helpers.js';
import { compileTranslated } from './browser_compile.js';

bindWorkerApi({
  buildEboot(sources) {
    return compileTranslated(sources, {
      line: text => self.postMessage({event: 'line', text}),
      step: (fraction, text) => self.postMessage({event: 'step', fraction, text}),
    });
  },
});

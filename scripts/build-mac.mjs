import { copyFileSync, mkdirSync, mkdtempSync, rmSync, existsSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { packager } from '@electron/packager';
import meta from '../package.json' with { type: 'json' };

const arch = process.argv[2]?.split('=')[1];
if (!['arm64', 'x64'].includes(arch)) throw Error('Expected --arch=arm64 or --arch=x64');
mkdirSync('.cache', { recursive: true });
const staging = mkdtempSync(join('.cache', 'mac-'));
const app = join(staging, 'app');
const core = join(staging, 'core');
function copy(file, base) {
  const target = join(base, file);
  mkdirSync(dirname(target), { recursive: true });
  copyFileSync(file, target);
}
try {
  for (const file of ['package.json', 'LICENSE', 'mac/main.cjs', 'mac/codex.cjs',
    'mac/preload.cjs', 'mac/routes.cjs', 'mac/tunnel.cjs',
    'src/Connect.html', 'src/Connect.css', 'src/Connect.js']) copy(file, app);
  copy('core/xray', staging);
  for (const name of ['LICENSE', 'LICENSE.txt', 'geoip.dat', 'geosite.dat']) {
    const file = join('core', name);
    if (existsSync(file)) copy(file, staging);
  }
  await packager({ dir: app, name: meta.productName, platform: 'darwin', arch,
    electronVersion: meta.devDependencies.electron, out: 'dist', overwrite: true,
    appBundleId: 'app.qzy.connect', extraResource: [core], prune: false });
} finally {
  rmSync(staging, { recursive: true, force: true });
}

import fs from 'node:fs/promises';
import { constants as fsConstants } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';

// Stdout carries protocol lines only; route every console writer to stderr.
for (const name of ['log', 'info', 'debug', 'warn']) console[name] = (...args) => console.error(...args);

const { createLineReader, createDispatcher, encodeLine } = await import('./protocol.mjs');
const { DownloadEngine } = await import('../core/engine.mjs');
const { startBridge } = await import('../core/bridge.mjs');
const require = createRequire(import.meta.url);
const registration = require('../desktop/browser-registration.cjs');
const browserSetup = require('../desktop/browser-setup.cjs');
const extensionStore = require('../desktop/extension-store.cjs');
const { copyIfChanged } = require('../desktop/resource-copy.cjs');

const argv = process.argv.slice(2);
const option = name => { const i = argv.indexOf(name); return i >= 0 ? argv[i + 1] : undefined; };
const [dataDir, downloadDir, appExe] = ['--data-dir', '--download-dir', '--app-exe'].map(option);
if (!dataDir || !downloadDir || !appExe) {
  console.error('Usage: host.mjs --data-dir <dir> --download-dir <dir> --app-exe <path> [--packaged] [--bridge-port <n>] [--import-legacy-history]');
  process.exit(2);
}
const packaged = argv.includes('--packaged');
const bridgePort = option('--bridge-port') === undefined ? 17843 : Number(option('--bridge-port'));

const send = value => process.stdout.write(encodeLine(value));
const emit = (event, data) => send({ event, data });
const fail = (title, error) => emit('error', { title, message: error?.message ?? String(error) });

await fs.mkdir(dataDir, { recursive: true });
try {
  // Opt-in: an isolated --data-dir must never resume the real profile's downloads.
  if (argv.includes('--import-legacy-history') && process.env.APPDATA) await fs.copyFile(path.join(process.env.APPDATA, 'Awesome Downloader', 'downloads.json'), path.join(dataDir, 'downloads.json'), fsConstants.COPYFILE_EXCL);
} catch (error) { if (!['ENOENT', 'EEXIST'].includes(error.code)) throw error; }

const engine = await new DownloadEngine({ dataDirectory: dataDir, downloadDirectory: downloadDir }).init();
let uiReady, abandonUi;
const uiReadyPromise = new Promise((resolve, reject) => { uiReady = resolve; abandonUi = reject; });
uiReadyPromise.catch(() => {});
let bridge = null;
try {
  bridge = await startBridge(engine, { dataDirectory: dataDir, port: bridgePort, onDownload: async payload => {
    await uiReadyPromise;
    const reviewOnly = payload.startNow !== true && engine.settings.confirmBrowserDownloads;
    const ids = await engine.add({ ...payload, reviewOnly, reuseActive: true });
    emit('openProgress', { id: ids[0] });
    return ids;
  } });
} catch (error) { fail('Browser connection unavailable', error); }

const root = path.join(import.meta.dirname, '..');
let integrationRoot = root;
if (packaged) {
  integrationRoot = path.join(dataDir, 'BrowserIntegration');
  await fs.mkdir(integrationRoot, { recursive: true });
  await fs.cp(path.join(root, 'extension'), path.join(integrationRoot, 'extension'), { recursive: true });
  // Windows locks a running connector: leave an identical one untouched.
  await fs.cp(path.join(root, 'integration'), path.join(integrationRoot, 'integration'), { recursive: true, filter: copyIfChanged });
}
await fs.writeFile(path.join(integrationRoot, 'integration', 'native-host.cmd'),
  `@echo off\r\n"${process.execPath.replaceAll('%', '%%')}" "%~dp0native-host.cjs"\r\n`);
try { await registration.prepareNativeHost(integrationRoot, process.execPath); }
catch (error) { console.error(`prepareNativeHost failed: ${error.message}`); }
await fs.writeFile(path.join(integrationRoot, 'integration', 'desktop-launch.json'), JSON.stringify({ executable: appExe, args: ['--browser-download'] }));

const context = { dataDirectory: dataDir, integrationRoot };
const firefoxPath = path.join(dataDir, 'NativeMessaging', 'firefox-extension');
let connectedBrowsers = [], browsers = [], connectionError = '';
const connectBrowsers = async () => {
  try {
    const inspected = await registration.connectInstalledBrowsers(context, { includeSetupState: true });
    connectedBrowsers = inspected.filter(browser => browser.connected);
    const setupStates = new Map(inspected.map(browser => [browser.browser, browser.setupState]));
    const connected = new Map(connectedBrowsers.map(item => [item.browser, item]));
    browsers = await Promise.all(Object.keys(browserSetup.DEFINITIONS).map(async name => {
      const executable = (await browserSetup.findBrowserExecutable(name)) || null;
      const connection = connected.get(name);
      return {
        name, installed: Boolean(executable), connected: Boolean(connection), executable,
        setupState: connection ? 'connected' : setupStates.get(name) || 'missing',
        profiles: connection?.profiles || 0,
        extensionPage: browserSetup.definitionFor(name).url,
        storeUrl: extensionStore.storeBrowser(name) ? extensionStore.STORE_URL : null,
        extensionPath: name === 'Firefox' ? firefoxPath : path.join(integrationRoot, 'extension'),
        support: 'supported'
      };
    }));
    connectionError = '';
  } catch (error) { connectionError = error.message; }
};
await connectBrowsers();
const integrationInfo = () => ({ port: bridge?.port || null, connectedBrowsers, browsers, connectionError, extensionPath: path.join(integrationRoot, 'extension'), integrationPath: path.join(integrationRoot, 'integration'), packaged, executable: appExe });
const snapshot = () => ({ ...engine.snapshot(), integration: integrationInfo() });
const browserScan = setInterval(async () => { await connectBrowsers(); emit('change', snapshot()); }, 15000);
browserScan.unref();

let shutdownPromise;
const shutdown = () => shutdownPromise ??= (async () => {
  clearInterval(browserScan);
  // Backstop: a stuck close must not leave the process holding the bridge port.
  setTimeout(() => process.exit(0), 5000).unref();
  // Release bridge requests parked on the UI so server.close can finish.
  abandonUi(new Error('Desktop app is shutting down.'));
  // Concurrent: a slow bridge request (e.g. /formats) must not starve engine cleanup past the backstop.
  const [bridgeClosed, engineClosed] = await Promise.allSettled([bridge?.close(), engine.close()]);
  if (bridgeClosed.status === 'rejected') console.error(`bridge close failed: ${bridgeClosed.reason?.message}`);
  if (engineClosed.status === 'rejected') console.error(`engine close failed: ${engineClosed.reason?.message}`);
  process.exit(0);
})();

const shellActions = new Set(['open', 'openWith', 'reveal']);
const handlers = {
  snapshot,
  add: data => engine.add(data),
  review: data => engine.reviewDownload(data),
  action: async ({ id, action }) => {
    if (shellActions.has(action)) throw new Error('This action is handled by the desktop app.');
    if (!engine.downloads.some(d => d.id === id)) throw new Error('Download not found.');
    return engine.action(id, action);
  },
  settings: data => engine.updateSettings(data),
  integration: async () => { await connectBrowsers(); return integrationInfo(); },
  registerBrowser: data => registration.registerBrowser(data, context),
  browserSetup: async ({ action, browser } = {}) => {
    if (action === 'store') {
      if (!extensionStore.storeBrowser(browser)) throw new Error('Store setup is unavailable for this browser.');
      await registration.registerBrowser({ browser, extensionId: extensionStore.EXTENSION_ID }, context);
      return browserSetup.openExtensionStore(browser);
    }
    if (action === 'open') return browserSetup.openBrowser(browser);
    if (action !== 'prepare' && action !== 'folder') throw new Error('Unknown browser setup action.');
    const firefox = browser === 'Firefox';
    if (firefox && (action === 'prepare' || !(await fs.access(firefoxPath).then(() => true, () => false)))) {
      await registration.registerBrowser({ browser, extensionId: 'awesome-downloader@morluto.local' }, context);
      if (action === 'prepare') await connectBrowsers();
    }
    return { extensionPath: firefox ? firefoxPath : path.join(integrationRoot, 'extension') };
  },
  uiReady: () => { uiReady(); return null; },
  shutdown: () => { setImmediate(shutdown); return null; }
};

engine.on('change', () => emit('change', snapshot()));
engine.on('complete', d => emit('complete', { id: d.id, filename: d.filename, path: d.path }));
const dispatch = createDispatcher({ handlers, send });
process.stdin.on('data', createLineReader(dispatch, error => console.error(`invalid message: ${error.message}`)));
process.stdin.on('end', shutdown);
emit('ready', null);

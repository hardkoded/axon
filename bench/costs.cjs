// What each attribute costs the app under test: node bench/costs.cjs <App> [rounds]
process.env.MAKOMATIC_PROFILE = '1';
const path = require('node:path');
const root = process.env.E2E_REPO;
if (!root) throw new Error('set E2E_REPO to a built checkout of https://github.com/e2e-inc/e2e (Rust driver and desktop testbed apps)');
const makomatic = path.resolve(__dirname, `../dist/makomatic.darwin-${process.arch}.node`);
const rust = require(path.join(root, `packages/desktop/desktop.darwin-${process.arch}.node`));
const dotnet = require(makomatic);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
(async () => {
  const name = process.argv[2] ?? 'TaskBoard';
  const app = name.endsWith('.app') ? path.resolve(name) : path.join(root, 'apps/desktop-testbed/build', `${name}.app`);
  const token = `costs-${Date.now()}`;
  const started = await rust.launch({ path: app, arguments: [], environment: { HOME: process.env.HOME, PATH: process.env.PATH, E2E_DESKTOP_LAUNCH: token }, token, activate: false, timeoutMs: 20000, claimMs: 5000 });
  const pid = started.data.pid;
  try {
    let window;
    for (let tries = 0; tries < 40 && !window; tries++) { window = (await rust.listWindows(pid)).data?.find((entry) => entry.accessible); if (!window) await sleep(250); }
    await sleep(1500);
    const costs = await dotnet.attributeCosts(pid, window.id, Number(process.argv[3] ?? 30));
    if (!costs.ok) throw new Error(JSON.stringify(costs.error));
    const us = (n) => n.toFixed(1).padStart(7);
    const { alone, ['all 20 without']: without, ...rest } = costs.data;
    console.log(name, rest);
    console.log('attribute'.padEnd(24), 'alone us', ' saved by leaving it out of the batch, us');
    for (const key of Object.keys(alone)) console.log(key.padEnd(24), us(alone[key]), us(rest['all 20'] - without[key]));
  } finally { process.kill(pid); }
})();

// Where Makomatic's snapshot time goes, by kind of request: MAKOMATIC_PROFILE=1 node bench/profile.cjs <App>
process.env.MAKOMATIC_PROFILE = '1';
process.env.MAKOMATIC_THREADS ??= '0';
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
  const token = `profile-${Date.now()}`;
  const started = await rust.launch({ path: app, arguments: [], environment: { HOME: process.env.HOME, PATH: process.env.PATH, E2E_DESKTOP_LAUNCH: token }, token, activate: false, timeoutMs: 20000, claimMs: 5000 });
  const pid = started.data.pid;
  try {
    let window;
    for (let tries = 0; tries < 40 && !window; tries++) { window = (await rust.listWindows(pid)).data?.find((entry) => entry.accessible); if (!window) await sleep(250); }
    await sleep(1500);
    const ask = { pid, windowId: window.id, maxDepth: 64, interactive: false, offscreenItems: false, timeoutMs: 30000 };
    for (let warm = 0; warm < 20; warm++) await dotnet.snapshot(ask);
    dotnet.profile();
    const runs = 100;
    const from = process.hrtime.bigint();
    for (let run = 0; run < runs; run++) await dotnet.snapshot(ask);
    const total = Number(process.hrtime.bigint() - from) / 1e6;
    console.log(`${name}: ${runs} snapshots, ${(total / runs).toFixed(2)} ms each as JavaScript sees it\n${dotnet.profile()}`);
  } finally { process.kill(pid); }
})();

// Runs two drivers on the same windows: checks their answers are the same, then times them. By default the Rust
// driver against Makomatic; BENCH_A and BENCH_B name any two addon files, BENCH_A_NAME and BENCH_B_NAME their labels.
//   node bench/compare.cjs [--runs 200] [--app SignInForm|TaskBoard|<path.app>]...
const path = require('node:path');
const { parseArgs } = require('node:util');
const root = process.env.E2E_REPO;
if (!root) throw new Error('set E2E_REPO to a built checkout of https://github.com/e2e-inc/e2e (Rust driver and desktop testbed apps)');
const makomatic = path.resolve(__dirname, `../dist/makomatic.darwin-${process.arch}.node`);
const arch = process.arch;
const rust = require(process.env.BENCH_A ?? path.join(root, `packages/desktop/desktop.darwin-${arch}.node`));
const dotnet = require(process.env.BENCH_B ?? makomatic);
const [nameA, nameB] = [process.env.BENCH_A_NAME ?? 'Rust', process.env.BENCH_B_NAME ?? 'Makomatic'];
const { values } = parseArgs({ options: { runs: { type: 'string', default: '200' }, app: { type: 'string', multiple: true }, pid: { type: 'string', multiple: true }, json: { type: 'string' } } });
const runs = Number(values.runs);
const apps = (values.app ?? ['SignInForm', 'TaskBoard']).map((name) => (name.endsWith('.app') ? path.resolve(name) : path.join(root, 'apps/desktop-testbed/build', `${name}.app`)));
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A snapshot with the ids that differ run to run taken out: the snapshot id, and with it the prefix of every ref. */
function normal(value) {
  return JSON.parse(JSON.stringify(value, (key, item) => (key === 'snapshot_id' ? 's' : key === 'ref_id' ? item.replace(/^@[^:]+:/, '@s:') : item)));
}
function sorted(value) {
  if (Array.isArray(value)) return value.map(sorted);
  if (value && typeof value === 'object') return Object.fromEntries(Object.keys(value).sort().map((key) => [key, sorted(value[key])]));
  return value;
}
const same = (a, b) => JSON.stringify(sorted(normal(a))) === JSON.stringify(sorted(normal(b)));
function count(node) { return 1 + (node.children ?? []).reduce((sum, child) => sum + count(child), 0); }
function firstDifference(a, b, at = '$') {
  if (JSON.stringify(sorted(a)) === JSON.stringify(sorted(b))) return undefined;
  if (a && b && typeof a === 'object' && typeof b === 'object') {
    for (const key of new Set([...Object.keys(a), ...Object.keys(b)])) {
      const found = firstDifference(a[key], b[key], `${at}.${key}`);
      if (found) return found;
    }
  }
  return `${at}: a ${JSON.stringify(a)?.slice(0, 160)} | b ${JSON.stringify(b)?.slice(0, 160)}`;
}
function stats(samples) {
  const ordered = [...samples].sort((a, b) => a - b);
  const at = (q) => ordered[Math.min(ordered.length - 1, Math.floor(q * ordered.length))];
  return { median: at(0.5), p95: at(0.95), min: ordered[0], mean: samples.reduce((a, b) => a + b, 0) / samples.length };
}
async function time(call) { const from = process.hrtime.bigint(); await call(); return Number(process.hrtime.bigint() - from) / 1e6; }

/** Times `rustCall` and `dotnetCall` in alternating order, so drift in the app or the machine hits both alike. */
async function race(name, rustCall, dotnetCall) {
  const samples = { rust: [], dotnet: [] };
  for (let warm = 0; warm < 10; warm++) { await rustCall(); await dotnetCall(); }
  for (let run = 0; run < runs; run++) {
    if (run % 2 === 0) { samples.rust.push(await time(rustCall)); samples.dotnet.push(await time(dotnetCall)); }
    else { samples.dotnet.push(await time(dotnetCall)); samples.rust.push(await time(rustCall)); }
  }
  const [r, d] = [stats(samples.rust), stats(samples.dotnet)];
  return { name, rust: r, dotnet: d, speedup: r.median / d.median };
}

async function launch(app) {
  const token = `bench-${process.pid}-${Date.now()}`;
  const started = await rust.launch({ path: app, arguments: [], environment: { HOME: process.env.HOME, PATH: process.env.PATH, E2E_DESKTOP_LAUNCH: token }, token, activate: false, timeoutMs: 20000, claimMs: 5000 });
  if (!started.ok) throw new Error(`launch ${app}: ${JSON.stringify(started.error)}`);
  return started.data.pid;
}
async function windowOf(pid) {
  for (let tries = 0; tries < 60; tries++) {
    const listed = await rust.listWindows(pid);
    const window = listed.ok && listed.data.find((entry) => entry.accessible && !entry.system);
    if (window) return window;
    await sleep(250);
  }
  throw new Error(`process ${pid} shows no accessible window (is a full-screen app covering the desktop?)`);
}

(async () => {
  const results = [];
  let failed = false;
  const targets = [];
  for (const app of apps) targets.push({ label: path.basename(app, '.app'), pid: await launch(app), owned: true });
  for (const pid of values.pid ?? []) targets.push({ label: `pid ${pid}`, pid: Number(pid), owned: false });
  try {
    for (const target of targets) {
      const window = await windowOf(target.pid);
      await sleep(1500);
      for (const [mode, options] of [['full', { interactive: false, offscreenItems: false }], ['interactive', { interactive: true, offscreenItems: false }], ['offscreen items', { interactive: false, offscreenItems: true }]]) {
        const ask = { pid: target.pid, windowId: window.id, maxDepth: 64, timeoutMs: 30000, ...options };
        const [a, b] = [await rust.snapshot(ask), await dotnet.snapshot(ask)];
        const nodes = a.ok ? count(a.data.tree) : 0;
        const equal = same(a, b);
        if (!equal) { failed = true; console.error(`DIFFERENT ${target.label} snapshot (${mode}): ${firstDifference(sorted(normal(a)), sorted(normal(b)))}`); }
        const timed = await race(`${target.label} snapshot, ${mode} (${nodes} nodes)`, () => rust.snapshot(ask), () => dotnet.snapshot(ask));
        results.push({ ...timed, equal });
      }
      const [a, b] = [await rust.listWindows(target.pid), await dotnet.listWindows(target.pid)];
      const equal = same(a, b);
      if (!equal) { failed = true; console.error(`DIFFERENT ${target.label} listWindows: ${firstDifference(sorted(a), sorted(b))}`); }
      results.push({ ...(await race(`${target.label} listWindows`, () => rust.listWindows(target.pid), () => dotnet.listWindows(target.pid))), equal });
    }
  } finally {
    for (const target of targets) if (target.owned) try { process.kill(target.pid); } catch {}
  }
  const ms = (n) => n.toFixed(2);
  console.log(`\n| Call | ${nameA} median (p95) ms | ${nameB} median (p95) ms | ${nameB} vs ${nameA} | Same answer |\n| --- | --- | --- | --- | --- |`);
  for (const r of results) console.log(`| ${r.name} | ${ms(r.rust.median)} (${ms(r.rust.p95)}) | ${ms(r.dotnet.median)} (${ms(r.dotnet.p95)}) | ${r.speedup.toFixed(2)}x | ${r.equal ? 'yes' : 'NO'} |`);
  if (values.json) require('node:fs').writeFileSync(values.json, JSON.stringify(results, null, 2));
  process.exit(failed ? 1 : 0);
})().catch((error) => { console.error(error); process.exit(2); });

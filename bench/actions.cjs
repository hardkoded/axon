// Times the calls that act on an app, with two drivers on the same testbed windows. By default the Rust driver
// against Makomatic; BENCH_A and BENCH_B name any two addon files, BENCH_A_NAME and BENCH_B_NAME their labels.
// It focuses fields, types, presses keys and clicks in the e2e testbed apps it launches, in the background.
//   node bench/actions.cjs [--runs 100]
const path = require('node:path');
const os = require('node:os');
const fs = require('node:fs');
const { parseArgs } = require('node:util');
const root = process.env.E2E_REPO;
if (!root) throw new Error('set E2E_REPO to a built checkout of https://github.com/e2e-inc/e2e (Rust driver and desktop testbed apps)');
const arch = process.arch;
const a = require(process.env.BENCH_A ?? path.join(root, `packages/desktop/desktop.darwin-${arch}.node`));
const b = require(process.env.BENCH_B ?? path.resolve(__dirname, `../dist/makomatic.darwin-${arch}.node`));
const [nameA, nameB] = [process.env.BENCH_A_NAME ?? 'Rust', process.env.BENCH_B_NAME ?? 'Makomatic'];
const { values } = parseArgs({ options: { runs: { type: 'string', default: '100' }, json: { type: 'string' } } });
const runs = Number(values.runs);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const app = (name) => path.join(root, 'apps/desktop-testbed/build', `${name}.app`);

function stats(samples) {
  const ordered = [...samples].sort((x, y) => x - y);
  const at = (q) => ordered[Math.min(ordered.length - 1, Math.floor(q * ordered.length))];
  return { median: at(0.5), p95: at(0.95), min: ordered[0] };
}
/** Times one call and checks that it answered ok: a refusal would be fast and say nothing about the work. */
async function time(call, name) {
  const from = process.hrtime.bigint();
  const answer = await call();
  const took = Number(process.hrtime.bigint() - from) / 1e6;
  if (!answer.ok) throw new Error(`${name}: ${JSON.stringify(answer.error)}`);
  return took;
}
/** Times both drivers in alternating order, so drift in the app or the machine hits both alike. */
async function race(name, callA, callB, count = runs) {
  const samples = { a: [], b: [] };
  for (let warm = 0; warm < 5; warm++) { await time(callA, `${name} (${nameA})`); await time(callB, `${name} (${nameB})`); }
  for (let run = 0; run < count; run++) {
    if (run % 2 === 0) { samples.a.push(await time(callA, `${name} (${nameA})`)); samples.b.push(await time(callB, `${name} (${nameB})`)); }
    else { samples.b.push(await time(callB, `${name} (${nameB})`)); samples.a.push(await time(callA, `${name} (${nameA})`)); }
  }
  const [x, y] = [stats(samples.a), stats(samples.b)];
  return { name, a: x, b: y, speedup: x.median / y.median };
}
async function launch(name) {
  const token = `bench-${process.pid}-${Date.now()}-${name}`;
  const started = await a.launch({ path: app(name), arguments: [], environment: { HOME: process.env.HOME, PATH: process.env.PATH, E2E_DESKTOP_LAUNCH: token }, token, activate: false, timeoutMs: 20000, claimMs: 5000 });
  if (!started.ok) throw new Error(`launch ${name}: ${JSON.stringify(started.error)}`);
  return started.data.pid;
}
async function windowOf(pid) {
  for (let tries = 0; tries < 60; tries++) {
    const listed = await a.listWindows(pid);
    const window = listed.ok && listed.data.find((entry) => entry.accessible && !entry.system);
    if (window) return window;
    await sleep(250);
  }
  throw new Error(`process ${pid} shows no accessible window (is the Mac locked, or a full-screen app covering the desktop?)`);
}
function find(node, test) {
  if (test(node)) return node;
  for (const child of node.children ?? []) { const found = find(child, test); if (found) return found; }
  return undefined;
}
/** The refs one driver hands out for the controls the benchmark acts on: each driver keeps its own refs. */
async function refsOf(driver, pid, windowId) {
  const taken = await driver.snapshot({ pid, windowId, maxDepth: 64, interactive: false, offscreenItems: false, timeoutMs: 30000 });
  if (!taken.ok) throw new Error(`snapshot: ${JSON.stringify(taken.error)}`);
  const field = find(taken.data.tree, (node) => node.role === 'textfield' && node.ref_id);
  const box = find(taken.data.tree, (node) => node.role === 'checkbox' && node.ref_id);
  if (!field || !box) throw new Error('the sign-in form shows no text field or no checkbox');
  return { field: field.ref_id, box: box.ref_id };
}

(async () => {
  const results = [];
  const pids = [];
  const shot = path.join(os.tmpdir(), `makomatic-bench-${process.pid}.png`);
  try {
    const form = await launch('SignInForm');
    pids.push(form);
    const window = await windowOf(form);
    await sleep(1500);
    const [refsA, refsB] = [await refsOf(a, form, window.id), await refsOf(b, form, window.id)];
    const act = (driver, refs, action, extra = {}) => () => driver.act({ ref: refs[extra.on ?? 'field'], action, timeoutMs: 30000, ...extra.options });
    const both = (make) => [make(a, refsA), make(b, refsB)];

    results.push(await race('menuBar', ...both((driver) => () => driver.menuBar(form, 30000))));
    results.push(await race('menuLevel, top level', ...both((driver) => () => driver.menuLevel({ pid: form, path: [], timeoutMs: 30000 }))));
    results.push(await race('act: focus a field that has the focus', ...both((driver, refs) => act(driver, refs, 'focus'))));
    results.push(await race('act: setValue on a text field', ...both((driver, refs) => act(driver, refs, 'setValue', { options: { value: 'ada@example.com' } }))));
    results.push(await race('act: clear a text field', ...both((driver, refs) => act(driver, refs, 'clear'))));
    results.push(await race('act: click a checkbox', ...both((driver, refs) => act(driver, refs, 'click', { on: 'box' }))));
    const focus = async (driver, refs) => { const done = await driver.act({ ref: refs.field, action: 'clear', timeoutMs: 30000 }); if (!done.ok) throw new Error(JSON.stringify(done.error)); return driver.act({ ref: refs.field, action: 'focus', timeoutMs: 30000 }); };
    await focus(a, refsA);
    results.push(await race('typeText, 8 characters', ...both((driver) => () => driver.typeText({ pid: form, windowId: window.id, text: 'abcdefgh', physical: false, timeoutMs: 30000 })), Math.min(runs, 30)));
    await focus(a, refsA);
    results.push(await race('press, one key', ...both((driver) => () => driver.press({ pid: form, windowId: window.id, combo: 'right', physical: false, timeoutMs: 30000 }))));
    results.push(await race('screenshot of a window', ...both((driver) => () => driver.screenshot({ windowId: window.id, path: shot, timeoutMs: 30000 })), Math.min(runs, 20)));

    const timer = await launch('FocusTimer');
    pids.push(timer);
    await sleep(2500);
    const items = { pid: timer, maxDepth: 64, interactive: false, offscreenItems: false, timeoutMs: 30000 };
    results.push(await race('statusItems of a menu bar app', ...both((driver) => () => driver.statusItems(items))));
  } finally {
    for (const pid of pids) try { process.kill(pid); } catch {}
    fs.rmSync(shot, { force: true });
  }
  const ms = (n) => n.toFixed(2);
  console.log(`\n| Call | ${nameA} median (p95) ms | ${nameB} median (p95) ms | ${nameB} vs ${nameA} |\n| --- | --- | --- | --- |`);
  for (const r of results) console.log(`| ${r.name} | ${ms(r.a.median)} (${ms(r.a.p95)}) | ${ms(r.b.median)} (${ms(r.b.p95)}) | ${r.speedup.toFixed(2)}x |`);
  if (values.json) fs.writeFileSync(values.json, JSON.stringify(results, null, 2));
})().catch((error) => { console.error(error); process.exit(2); });

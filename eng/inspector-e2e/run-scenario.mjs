// Automatic mode: runs the whole scenario in visible Inspector windows, checks the outcome, writes a report.
// Usage: node run-scenario.mjs <state.json> <report-dir> <tasks-per-session>
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { readState, openWindow, connect, showWorkForm, startWork, readTasks, pickTool } from './ui.mjs';
import { quickScenarios } from './quick.mjs';
import { failureScenarios } from './failure.mjs';
import { azureFailureScenarios } from './failure-azure.mjs';
import { createAzureProvider, parseEvents } from './azure.mjs';
import { notCheckedLine } from './azure-db.mjs';

const [stateFile, outDir, tasksArg = '3', failureArg = ''] = process.argv.slice(2);
const skipFailure = failureArg === 'skip-failure';
const tasksPerSession = Number(tasksArg);
const state = readState(stateFile);
const nameOf = (i) => (typeof i === 'string' ? i : nameOf(i?.name ?? i?.Name ?? i?.value ?? String(i)));
const instanceNames = state.instances.map(nameOf);
const started = Date.now();
const log = (m) => console.log(`[${new Date().toTimeString().slice(0, 8)}] ${m}`);

// What differs between the targets: what records what ran, and which failure scenarios exist.
// local: the server logs of Docker Compose (kill and stop of an instance); azure: the task database and revision restart
// (scale-in is skipped there).
const isAzure = state.target === 'azure';
const provider = isAzure ? createAzureProvider(state, log) : {
  kind: 'local', label: 'local Docker Compose', sessionTimeoutMs: 6 * 60 * 1000,
  async readLogs() {
    const composeDir = path.resolve(path.dirname(stateFile), '..', '..', '..', 'deploy', 'compose');
    const text = execFileSync('docker', ['compose', '--profile', 'postgres', '-p', state.project, 'logs', '--no-log-prefix', '--no-color'],
      { cwd: composeDir, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, env: { ...process.env, MCPTASKS_PROJECT: state.project }, stdio: ['ignore', 'pipe', 'ignore'] });
    return { text, checks: [] };
  },
};
const TIMEOUT_MS = provider.sessionTimeoutMs;
if (isAzure) {
  log(`target: azure environment ${state.azure.env}, replicas ${instanceNames.join(', ')}; the abrupt-crash scenario is not available in Azure (no way to kill one replica) and is skipped`);
  provider.start();
}

const sessions = [];

async function runSession(session, index) {
  const video = path.join(outDir, `video-session-${session.n}`);
  const { browser, context, page } = await openWindow(session, index, { slowMo: 250, record: video });
  const record = { n: session.n, owner: session.owner, assigned: session.assigned, markers: [], timeline: [], final: null, error: null, browser, context, page, video };
  sessions.push(record);
  try {
    await connect(page, session);
    log(`session ${session.n}: connected to ${session.assigned} as ${session.owner}`);
    await showWorkForm(page, { firstTime: true });
    // short scenarios first (cancel, ask answered / declined / dialog cancelled, fail, big)
    const quick = await quickScenarios(page, session.n, log, outDir, { trackIds: isAzure });
    record.quickChecks = quick.checks;
    record.quickInfo = quick.info;
    for (let t = 1; t <= tasksPerSession; t++) {
      await pickTool(page, 'work');
      const marker = `s${session.n}-t${t}`;
      await startWork(page, marker);
      record.markers.push(marker);
      log(`session ${session.n}: started ${marker}`);
    }
    await page.waitForTimeout(8000);   // let the first progress messages arrive before the screenshot
    await page.screenshot({ path: path.join(outDir, `session-${session.n}-started.png`) });
    // Watch until every task of this session is completed (or the time limit passes).
    while (Date.now() - started < TIMEOUT_MS) {
      const view = await readTasks(page);
      record.timeline.push({ at: Math.round((Date.now() - started) / 1000), tasks: view.tasks.map((x) => ({ id: x.id, status: x.status, message: x.message })) });
      if (record.markers.every((m) => view.results.some((x) => x.marker === m))) break;
      await page.waitForTimeout(5000);
    }
    record.final = await readTasks(page);
    await page.screenshot({ path: path.join(outDir, `session-${session.n}-final.png`) });
  } catch (error) {
    record.error = error.message.split('\n')[0];
    log(`session ${session.n}: ERROR ${record.error}`);
    await page.screenshot({ path: path.join(outDir, `session-${session.n}-error.png`) }).catch(() => {});
  }
}

await Promise.all(state.sessions.map((s, i) => runSession(s, i)));

// Failure scenarios run afterwards. Local: crash and planned stop of an instance, in client 1's window.
// Azure: revision restart (scale-in skipped with a reason), with tasks started in every client's window.
let failure = { checks: [], records: [] };
const client1 = sessions.find((r) => r.n === state.sessions[0].n);
if (isAzure && !skipFailure && client1 && !client1.error) {
  try { failure = await azureFailureScenarios({ clients: sessions.filter((r) => !r.error).map((r) => ({ n: r.n, page: r.page })), log, cli: provider.cli }); }
  catch (error) { failure.checks.push({ name: 'failure scenarios ran to the end', ok: false, detail: error.message.split('\n')[0] }); }
} else if (!isAzure && !skipFailure && instanceNames.length >= 2 && client1 && !client1.error) {
  try { failure = await failureScenarios({ page: client1.page, state, log }); }
  catch (error) { failure.checks.push({ name: 'failure scenarios ran to the end', ok: false, detail: error.message.split('\n')[0] }); }
}

// ---- checks ---------------------------------------------------------------------------------
const checks = [];
const check = (name, ok, detail = '') => checks.push({ name, ok: !!ok, detail });

for (const r of sessions) {
  check(`session ${r.n}: connected and ran without error`, !r.error, r.error ?? '');
  const results = r.final?.results ?? [];
  for (const marker of r.markers) {
    const res = results.find((x) => x.marker === marker);
    check(`${marker}: finished with an identifying result`, res, res ? `on ${res.instance}, planned ${res.planned} s, ran ${res.ran} s` : 'no result seen');
    if (res) {
      check(`${marker}: planned time is 60 to 120 s`, res.planned >= 60 && res.planned <= 120, `${res.planned} s`);
      check(`${marker}: ran about the planned time`, res.ran >= res.planned - 1 && res.ran <= res.planned + 6, `planned ${res.planned} s, ran ${res.ran} s`);
      // app1/app2 report their service name; scaled replicas report their container id.
    check(`${marker}: result names the instance that ran it`, res.instance.length > 0, res.instance);
    }
    // progress: at least two different progress messages for this marker were seen while it ran
    const seen = new Set();
    for (const point of r.timeline) for (const t of point.tasks) {
      if (t.message.startsWith(`${marker}: `)) seen.add(t.message);
    }
    check(`${marker}: progress messages seen while running`, seen.size >= 2, [...seen].slice(0, 4).join(' | '));
  }
}
for (const r of sessions) for (const c of r.quickChecks ?? []) check(c.name, c.ok, c.detail);
for (const c of failure.checks) check(c.name, c.ok, c.detail);

// ---- checks against the record of what ran: the server logs (local) or the task database (azure) -
let logText = '';
let notChecked = [];
if (isAzure) {
  try {
    const result = await provider.judge(sessions, failure.records);
    for (const c of result.checks) check(c.name, c.ok, c.detail);
    notChecked = result.notChecked;
  } catch (error) { check('the task database could be read', false, error.message.split('\n')[0]); }
} else try {
  // Markers whose lines must be in the log.
  const ended = sessions.flatMap((r) => [...r.markers, ...Object.values(r.quickInfo?.markers ?? {})]);
  const startedOnly = [];
  for (const rec of failure.records) { if (rec.marker) ended.push(rec.marker); else if (rec.victimMarkers) startedOnly.push(...rec.victimMarkers); }
  const result = await provider.readLogs({ sinceMs: started - 2 * 60 * 1000, expect: { ended, started: startedOnly } });
  logText = result.text;
  for (const c of result.checks) check(c.name, c.ok, c.detail);
} catch (error) { check('server logs could be read', false, error.message.split('\n')[0]); }
const events = parseEvents(logText);
const eventsOf = (marker, kind) => events.filter((e) => e.marker === marker && e.kind === kind);
if (logText) {
  for (const r of sessions) {
    for (const marker of r.markers) {
      const started = eventsOf(marker, 'tool_started');
      const ended = eventsOf(marker, 'tool_ended');
      check(`${marker}: executed exactly once (server log)`, started.length === 1 && ended.length === 1 && ended[0].outcome === 'completed',
        `started ${started.length}x, ended ${ended.map((e) => e.outcome).join(',') || 'never'}`);
      const res = r.final?.results.find((x) => x.marker === marker);
      if (res && started[0]) check(`${marker}: result names the instance that logged it`, started[0].instance === res.instance, `log ${started[0].instance}, result ${res.instance}`);
    }
    const q = r.quickInfo?.markers ?? {};
    const expectOutcome = { cancel: 'cancelled', answer: 'completed', decline: 'completed', dialogcancel: 'cancelled|completed', fail: 'failed', big: 'completed' };
    // dialogcancel: the tool is either interrupted by the cancel or receives the "cancel" answer first; both are right (the UI check covers the task state)
    for (const [key, outcome] of Object.entries(expectOutcome)) {
      if (!q[key]) continue;
      const started = eventsOf(q[key], 'tool_started');
      const ended = eventsOf(q[key], 'tool_ended');
      check(`${q[key]}: executed once and ended ${outcome.replace("|", " or ")} (server log)`, started.length === 1 && ended.length === 1 && outcome.split('|').includes(ended[0].outcome),
        `started ${started.length}x, ended ${ended.map((e) => e.outcome).join(',') || 'never'}`);
    }
    if (q.cancel && r.quickInfo.cancelClickedAt) {
      const ended = eventsOf(q.cancel, 'tool_ended')[0];
      const delay = ended ? (ended.at - r.quickInfo.cancelClickedAt) / 1000 : null;
      check(`${q.cancel}: the running tool stops within 20 s of the cancel click`, delay !== null && delay >= -2 && delay <= 20, delay === null ? 'tool never ended' : `${delay.toFixed(1)} s`);
      const ticksAfter = [...logText.matchAll(new RegExp(`^(\\S+Z) info: \\S+ tool_tick tool=work marker=${q.cancel} .*$`, 'gm'))]
        .filter((m) => ended && Date.parse(m[1]) > ended.at + 1000).length;
      check(`${q.cancel}: no progress is produced after the cancel`, ticksAfter === 0, `${ticksAfter} late ticks`);
    }
  }
  // lost work fails, it is not retried: a task lost with its instance was started exactly once, on that instance
  for (const rec of failure.records) {
    if (rec.victimMarkers) {
      for (const m of rec.victimMarkers) {
        const started = eventsOf(m, 'tool_started');
        const expected = rec.victim;
        check(`${m}: lost task was not re-run on another instance (server log)`, started.length === 1 && started[0].instance === expected,
          `started ${started.length}x on ${started.map((e) => e.instance).join(',') || 'nowhere'}`);
      }
    } else if (rec.marker) {
      check(`${rec.marker}: executed once and ended completed (server log)`, eventsOf(rec.marker, 'tool_started').length === 1 && eventsOf(rec.marker, 'tool_ended').map((e) => e.outcome).join() === 'completed', '');
    }
  }
  // errors: only the deliberate `fail` runs may log an error
  // (and, while an instance is drained on purpose, its readiness check reports Unhealthy: that is the signal to the load balancer)
  const draining = failure.records.some((r) => r.kind === 'drain');
  const errorLines = logText.split('\n').filter((l) => /^\S+Z (fail|crit): /.test(l) && !/-fail\b|fail was asked to fail/.test(l)
    && !(draining && /HealthCheckService\S* Health check mcptasks-ready with status Unhealthy/.test(l)));
  check('no unexpected errors in the server logs', errorLines.length === 0, errorLines.slice(0, 2).map((l) => l.slice(0, 160)).join(' || '));
  const crashes = logText.split('\n').filter((l) => /Unhandled exception|stack overflow|OutOfMemory/i.test(l) && !/fail was asked/.test(l));
  check('no crashes in the server logs', crashes.length === 0, crashes.slice(0, 1).join(''));
}

// Which instance claims a task is up to the fleet, so no check depends on it (a few tasks can all land on one instance).
const idSets = sessions.map((r) => new Set((r.final?.tasks ?? []).map((t) => t.id)));
let overlap = 0;
idSets.forEach((a, i) => idSets.forEach((b, j) => { if (i < j) for (const id of a) if (b.has(id)) overlap++; }));
check('owner isolation: no session sees another session\'s tasks', overlap === 0, `${overlap} shared task ids`);
for (const r of sessions) {
  const foreign = (r.final?.results ?? []).filter((x) => !x.marker.startsWith(`s${r.n}-`));
  check(`session ${r.n}: sees only its own results`, foreign.length === 0, foreign.map((x) => x.marker).join(', '));
}

// ---- report ---------------------------------------------------------------------------------
for (const r of sessions) {
  await r.context.tracing.stop({ path: path.join(outDir, `trace-session-${r.n}.zip`) }).catch(() => {});
  await r.context.close().catch(() => {});
  await r.browser.close().catch(() => {});
}
const passed = checks.filter((c) => c.ok).length;
const failed = checks.length - passed;
const esc = (s) => String(s).replace(/[&<>]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' }[c]));
const rows = checks.map((c) => `<tr class="${c.ok ? 'ok' : 'bad'}"><td>${c.ok ? 'PASS' : 'FAIL'}</td><td>${esc(c.name)}</td><td>${esc(c.detail)}</td></tr>`).join('\n');
const taskRows = sessions.flatMap((r) => (r.final?.results ?? []).map((x) => `<tr><td>${r.n}</td><td>${r.owner}</td><td>${esc(x.marker)}</td><td>${x.instance}</td><td>${x.planned}</td><td>${x.ran}</td><td>${esc(x.started)}</td><td>${esc(x.ended)}</td></tr>`)).join('\n');
const html = `<!doctype html><meta charset="utf-8"><title>Inspector scenario report</title>
<style>body{font:14px Segoe UI,Arial;margin:24px}table{border-collapse:collapse;margin:12px 0}td,th{border:1px solid #bbb;padding:4px 8px;text-align:left}
.ok td:first-child{color:#0a7a2f;font-weight:600}.bad td:first-child{color:#b00020;font-weight:700}.bad{background:#fdecee}</style>
<h1>Inspector scenario report</h1>
<p>Target: ${esc(provider.label)}. ${new Date().toISOString()} &mdash; ${sessions.length} sessions, ${tasksPerSession} tasks each, ${instanceNames.length} instances (${instanceNames.join(', ')}).
<b>${passed} passed, ${failed} failed.</b> Duration ${Math.round((Date.now() - started) / 1000)} s.</p>
<h2>Checks</h2><table><tr><th></th><th>Check</th><th>Detail</th></tr>${rows}</table>
${notChecked.length ? `<h2>Not checked</h2><ul>${notChecked.map((c) => `<li>${esc(notCheckedLine(c))}</li>`).join('')}</ul>\n` : ''}<h2>Tasks</h2><table><tr><th>Session</th><th>Owner</th><th>Marker</th><th>Instance</th><th>Planned s</th><th>Ran s</th><th>Started</th><th>Ended</th></tr>${taskRows}</table>
<h2>Recordings</h2><p>Videos in <code>video-session-*</code>, traces in <code>trace-session-*.zip</code> (open with <code>npx playwright show-trace</code>), screenshots <code>session-*-*.png</code>.</p>`;
fs.writeFileSync(path.join(outDir, 'report.html'), html);
fs.writeFileSync(path.join(outDir, 'results.json'), JSON.stringify({ target: state.target ?? 'local', environment: state.azure?.env ?? null, passed, failed, checks, ...(isAzure ? { notChecked } : {}), sessions: sessions.map((r) => ({ n: r.n, owner: r.owner, assigned: r.assigned, markers: r.markers, results: r.final?.results ?? [], tasks: r.final?.tasks ?? [], timeline: r.timeline })) }, null, 1));
for (const c of notChecked) log(notCheckedLine(c));
log(`${passed} passed, ${failed} failed`);
for (const c of checks.filter((x) => !x.ok)) log(`FAIL: ${c.name} (${c.detail})`);
process.exit(failed === 0 ? 0 : 2);

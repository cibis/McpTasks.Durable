// Azure target (-Target azure): the checks judged from the environment's task database. task-db.ps1 runs the fixed read-only
// SELECTs and alone reads the connection string; this file gets rows only. Pure functions are exported for tests/azure.test.mjs.
import { spawn, spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const DB_HELPER = path.join(path.dirname(fileURLToPath(import.meta.url)), 'task-db.ps1');
/** Claims the local target proves with the server log and the database cannot show. */
export const NOT_CHECKED = [
  'the tool body was started exactly once (the database shows one task with one instance, not the number of tool starts)',
  'the running tool itself stops after the cancel (tasks/cancel ends the task at once; its end time is when the cancel was recorded)',
  'no progress is produced after the cancel',
  'no unexpected errors in the server logs',
  'no crashes in the server logs',
];
export const notCheckedLine = (claim) => `not checked on Azure: ${claim} (the database cannot show it)`;

const DRAIN_MESSAGE = /shut down before the task finished/;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// ---- running the helper -------------------------------------------------------------------------------------------------
export function helperArgs(action, { secretsFile, taskIds } = {}) {
  const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', DB_HELPER, '-Action', action, '-SecretsFile', secretsFile];
  if (taskIds) args.push('-TaskIds', taskIds.join(','));
  return args;
}
const shell = () => (process.platform === 'win32' ? 'powershell.exe' : 'pwsh');
const OPTIONS = { encoding: 'utf8', timeout: 120000, maxBuffer: 64 * 1024 * 1024, windowsHide: true };

export function runHelper(args) {
  const r = spawnSync(shell(), args, OPTIONS);
  return { code: r.status ?? 1, out: r.stdout ?? '', err: r.stderr || (r.error ? String(r.error.message) : '') };
}
/** The same without blocking the event loop (the browser windows go on meanwhile). */
export function runHelperAsync(args) {
  return new Promise((resolve) => {
    const child = spawn(shell(), args, { windowsHide: true, timeout: OPTIONS.timeout });
    let out = '', err = '';
    child.stdout.setEncoding('utf8').on('data', (d) => { out += d; });
    child.stderr.setEncoding('utf8').on('data', (d) => { err += d; });
    child.on('error', (e) => resolve({ code: 1, out, err: String(e.message) }));
    child.on('close', (code) => resolve({ code: code ?? 1, out, err }));
  });
}

export function parseHelperOutput(r) {
  const line = String(r.out).split(/\r?\n/).find((l) => l.startsWith('{'));
  let answer = null;
  try { answer = line ? JSON.parse(line) : null; } catch { /* judged below */ }
  if (answer?.ok && r.code === 0) return answer;
  const text = answer?.error ?? (String(r.err || r.out).trim().slice(0, 300) || '(no output)');
  throw new Error(`task database query failed${answer?.number ? ` (SQL error ${answer.number})` : ''}: ${text}`);
}

// ---- the database, as the run uses it -----------------------------------------------------------------------------------
export function createTaskDb({ secretsFile }, { run = runHelper, runAsync = runHelperAsync } = {}) {
  const names = new Map();     // instance id -> replica name; an instance row disappears after the instance is gone
  const remember = (rows) => { for (const r of rows) if (r.instanceId && r.instance) names.set(r.instanceId, r.instance); return rows; };
  const query = (action, extra = {}) => parseHelperOutput(run(helperArgs(action, { secretsFile, ...extra })));
  let offset = null;
  let timer = null, running = null, stopped = true;
  const db = {
    names,
    /** Database clock minus this machine's clock, in ms; measured once. */
    clockOffsetMs() { offset ??= Number(query('clock').offsetMs); return offset; },
    tasks(taskIds) { return taskIds.length ? remember(query('tasks', { taskIds }).rows) : []; },
    async readInstances() { remember(parseHelperOutput(await runAsync(helperArgs('instances', { secretsFile }))).rows); },
    /** Reads the instance names again and again until stop(), so that replicas that disappear later are known. */
    watch(intervalMs = 10000, log = () => {}) {
      stopped = false;
      let warned = false;
      const tick = () => {
        running = db.readInstances()
          .catch((e) => { if (!warned) { warned = true; log(`reading the instances from the task database failed: ${e.message}`); } })
          .finally(() => { if (!stopped) timer = setTimeout(tick, intervalMs); });
      };
      tick();
    },
    async stop() { stopped = true; clearTimeout(timer); await running; },
    /** The rows of the tasks, read again for a few seconds until each has made its final move. */
    async waitFinal(taskIds, { timeoutMs = 30000, pollMs = 2000 } = {}) {
      const deadline = Date.now() + timeoutMs;
      for (;;) {
        let rows = null, failure = null;
        try { rows = db.tasks(taskIds); } catch (e) { failure = e; }
        const final = rows && taskIds.every((id) => rows.some((r) => r.taskId === id && r.place === 'finished') && !rows.some((r) => r.taskId === id && r.place === 'active'));
        if (final || Date.now() >= deadline) { if (failure) throw failure; return rows; }
        await sleep(pollMs);
      }
    },
  };
  return db;
}

// ---- what the run expects of the database -------------------------------------------------------------------------------
/** The id of the task whose progress message carried the marker (as the Inspector page showed it). */
export function taskIdOf(session, marker) {
  const seen = [...(session.timeline ?? []).flatMap((p) => p.tasks), ...(session.final?.tasks ?? [])];
  return seen.find((t) => t.message.startsWith(`${marker}: `))?.id;
}

export function buildExpectations(sessions, records = []) {
  const list = [];
  for (const s of sessions) {
    const owner = s.owner;
    for (const marker of s.markers) {
      const ui = s.final?.results.find((x) => x.marker === marker);
      list.push({ marker, owner, id: taskIdOf(s, marker), tool: 'work', statuses: ['completed'], includes: [`work ${marker} finished on `], uiInstance: ui?.instance });
    }
    const q = s.quickInfo?.markers ?? {};
    const ids = s.quickInfo?.taskIds ?? {};
    const quick = {
      cancel: { tool: 'work', statuses: ['cancelled'] },
      answer: { tool: 'ask', statuses: ['completed'], includes: [`answer '42-s${s.n}' received on `, `marker=${q.answer}`], resultNamesInstance: true },
      decline: { tool: 'ask', statuses: ['completed'], includes: ['no answer (decline) on ', `marker=${q.decline}`], resultNamesInstance: true },
      // the tool is either interrupted by the cancel or receives the "cancel" answer first; both are right
      dialogcancel: { tool: 'ask', statuses: ['cancelled', 'completed'] },
      fail: { tool: 'fail', statuses: ['completed'], isError: true, includes: ['fail was asked to fail on ', `marker=${q.fail}`], resultNamesInstance: true },
      big: { tool: 'big', statuses: ['completed'], isError: true, includes: ['The tool result was too large'] },
    };
    for (const [key, e] of Object.entries(quick)) {
      if (!q[key]) continue;
      list.push({ marker: q[key], owner, id: ids[key], ...e, ...(key === 'cancel' ? { cancelClickedAt: s.quickInfo.cancelClickedAt } : {}) });
    }
  }
  const ownerOf = (marker) => sessions.find((s) => marker.endsWith(String(s.n)))?.owner;     // ar-L<n>, ar-S<n>
  for (const rec of records) {
    if (rec.victimMarkers) {
      for (const marker of rec.victimMarkers) {
        const long = /^ar-L/.test(marker);
        const base = { marker, owner: ownerOf(marker), id: rec.ids?.[marker], tool: 'work', placement: rec.placements?.[marker] };
        if (!long) list.push({ ...base, claim: 'ran once on the replica it started on and completed', statuses: ['completed'], includes: [`work ${marker} finished on `] });
        else if (rec.canDrain) list.push({ ...base, claim: 'lost task was not re-run: one finished row, drained, on its original replica', statuses: ['failed'], reason: 'drained', message: DRAIN_MESSAGE });
        else list.push({ ...base, claim: 'one row, on its original replica', statuses: ['completed', 'failed'] });
      }
    } else if (rec.marker) {
      list.push({ marker: rec.marker, owner: sessions[0]?.owner, id: rec.id, tool: 'work', statuses: ['completed'], includes: [`work ${rec.marker} finished on `], resultNamesInstance: true });
    }
  }
  return list;
}

/** The text of a stored tool result and whether it is a tool error. */
export function resultOf(row) {
  try {
    const r = JSON.parse(row.result);
    return { text: (r.content ?? []).map((c) => c.text ?? '').join('\n'), isError: r.isError === true };
  } catch { return { text: String(row.result ?? ''), isError: false }; }
}
export const instanceInResult = (text) => text.match(/(?:received|answer \(\w+\)|asked to fail|finished) on ([^\s;:]+)[;:]/)?.[1];

export function judgeTasks({ expected, rows, names, clockOffsetMs }) {
  const checks = [];
  const add = (name, ok, detail = '') => checks.push({ name, ok: !!ok, detail });
  const replica = (id) => (id ? names.get(id) : undefined);
  const unknown = (id) => replica(id) ?? `unknown (instance ${id ?? 'none'} not seen in mcptasks.instances)`;
  for (const e of expected) {
    const claim = e.claim ?? `ran as one task on one instance and ended ${e.statuses.join(' or ')}`;
    const name = `${e.marker}: ${claim} (database)`;
    if (!e.id) { add(name, false, 'the task id was not seen on the Inspector page'); continue; }
    const mine = rows.filter((r) => r.taskId === e.id);
    const finished = mine.filter((r) => r.place === 'finished');
    const active = mine.length - finished.length;
    const row = finished[0];
    if (finished.length !== 1 || active !== 0) { add(name, false, `task ${e.id}: ${finished.length} finished row(s), ${active} active`); continue; }
    const result = resultOf(row);
    const wrong = [];
    if (!row.instanceId) wrong.push('no instance');
    if (e.owner && row.owner !== e.owner) wrong.push(`owner ${row.owner}, expected ${e.owner}`);
    if (row.tool !== e.tool) wrong.push(`tool ${row.tool}, expected ${e.tool}`);
    if (!e.statuses.includes(row.status)) wrong.push(`status ${row.status}`);
    if (e.reason && row.reason !== e.reason) wrong.push(`reason ${row.reason || 'none'}, expected ${e.reason}`);
    if (e.message && !e.message.test(row.message)) wrong.push(`status message "${row.message}"`);
    if (e.isError !== undefined && result.isError !== e.isError) wrong.push(`tool error ${result.isError}`);
    const absent = (e.includes ?? []).filter((t) => !result.text.includes(t));
    if (absent.length) wrong.push(`result lacks "${absent[0]}": "${result.text.slice(0, 100)}"`);
    if (e.placement && replica(row.instanceId) !== e.placement) wrong.push(`stored instance ${unknown(row.instanceId)}, started on ${e.placement}`);
    add(name, wrong.length === 0, wrong.length ? wrong.join('; ') : `status ${row.status}${row.reason ? ` (${row.reason})` : ''}, instance ${unknown(row.instanceId)}`);

    const named = e.uiInstance ?? (e.resultNamesInstance ? instanceInResult(result.text) : undefined);
    if (e.uiInstance !== undefined || e.resultNamesInstance) {
      add(`${e.marker}: result names the instance stored with the task (database)`, named && replica(row.instanceId) === named, `stored ${unknown(row.instanceId)}, result ${named ?? 'names none'}`);
    }
    if (e.cancelClickedAt) {
      // both times on the database clock: ended_at as stored, the click shifted by the measured offset
      const delay = row.endedAtMs === null ? null : (row.endedAtMs - (e.cancelClickedAt + clockOffsetMs)) / 1000;
      add(`${e.marker}: recorded cancelled within 20 s of the cancel click (database clock)`, row.status === 'cancelled' && delay !== null && delay >= -2 && delay <= 20,
        delay === null ? 'no end time' : `${delay.toFixed(1)} s, status ${row.status}`);
    }
  }
  return checks;
}

/** All database checks of a run: waits a few seconds for final moves, then judges. */
export async function judgeFromDatabase(db, sessions, records, wait = {}) {
  const expected = buildExpectations(sessions, records);
  const ids = [...new Set(expected.map((e) => e.id).filter(Boolean))];
  const rows = await db.waitFinal(ids, wait);
  try { await db.readInstances(); } catch { /* the names seen so far are used; a missing one fails its check */ }
  return { checks: judgeTasks({ expected, rows, names: db.names, clockOffsetMs: db.clockOffsetMs() }), notChecked: NOT_CHECKED };
}

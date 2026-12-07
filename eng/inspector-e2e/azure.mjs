// Azure target (-Target azure): the Azure CLI wrapper, the replica parsers, and the provider that run-scenario.mjs uses
// instead of Docker (its checks come from the task database: azure-db.mjs). Pure functions are exported for
// eng/inspector-e2e/tests/azure.test.mjs.
// Nothing in this file prints or reads a secret: it needs the resource group, the app name, the base URL and the path of the secrets file.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createTaskDb, judgeFromDatabase } from './azure-db.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// ---- running az -----------------------------------------------------------------------------------------------------
/** The full path of az.cmd found on the PATH (a bare az.cmd started without a shell fails on some machines), or the plain name. */
export function resolveAz(env = process.env, platform = process.platform) {
  if (platform !== 'win32') return 'az';
  for (const dir of (env.PATH || env.Path || '').split(';').filter(Boolean)) {
    const candidate = path.join(dir.replace(/^"|"$/g, ''), 'az.cmd');
    if (fs.existsSync(candidate)) return candidate;
  }
  return 'az.cmd';
}

/** One argument as cmd.exe must get it: quoted when it has anything but plain characters. Refuses the characters that cannot be quoted safely. */
export function quoteArg(arg) {
  const s = String(arg);
  if (/["%^!\r\n]/.test(s)) throw new Error(`argument not allowed on a command line: ${s.slice(0, 40)}`);
  return /^[A-Za-z0-9_.\/:=@,\-\[\]]+$/.test(s) ? s : `"${s}"`;
}

/** Runs az; returns { code, out, err }. On Windows through cmd.exe with the full path of az.cmd. */
export function runAz(args, { timeoutMs = 10 * 60 * 1000 } = {}) {
  const exe = resolveAz();
  const win = process.platform === 'win32';
  const r = win
    ? spawnSync(`"${exe}" ${args.map(quoteArg).join(' ')}`, { shell: true, encoding: 'utf8', timeout: timeoutMs, maxBuffer: 256 * 1024 * 1024, windowsHide: true })
    : spawnSync(exe, args, { encoding: 'utf8', timeout: timeoutMs, maxBuffer: 256 * 1024 * 1024 });
  return { code: r.status ?? 1, out: r.stdout ?? '', err: r.stderr || (r.error ? String(r.error.message) : '') };
}

/** The text of a failed az call for an error message: stderr, or stdout when stderr is empty (some failures print only there). */
export function failText(r) {
  const text = (r.err && r.err.trim()) || (r.out && r.out.trim()) || '(no output)';
  return text.length > 600 ? `${text.slice(0, 600)} ...` : text;
}

// ---- pure helpers ---------------------------------------------------------------------------------------------------
export function parseReplicas(text) {
  return String(text).split(/\r?\n/).map((l) => l.trim()).filter((l) => l && !/^WARNING/i.test(l));
}

/** Replicas before and after a change: who was removed, who is new, who stayed. */
export function diffReplicas(before, after) {
  const a = new Set(after), b = new Set(before);
  return { removed: before.filter((r) => !a.has(r)), added: after.filter((r) => !b.has(r)), kept: before.filter((r) => a.has(r)) };
}
/**
 * Timing of the restart scenario. Container Apps start the new replicas first and signal the old ones only later (45 s or more
 * seen), so the drain window starts late. The long task is grace + 240 s (at most 600 s, the maximum of the work tool); the failure
 * is expected within stop delay + drain window + 60 s of the restart command. canDrain: the task outlasts the drain window by 120 s+.
 */
export function restartTimings(grace, { delayAllowance = 240, safetyMargin = 15, maxWork = 600 } = {}) {
  const drainWindow = Math.max(0, grace - safetyMargin);
  const longSeconds = Math.min(maxWork, grace + delayAllowance);
  return { drainWindow, longSeconds, delayAllowance, canDrain: longSeconds - drainWindow >= 120, drainedWithin: delayAllowance + drainWindow + 60 };
}
export const identifyVictims = (before, after) => diffReplicas(before, after).removed;

/** tool_started / tool_ended events from the console text of the instances (local target: docker compose logs). */
export function parseEvents(logText) {
  return [...logText.matchAll(/^(\S+Z) info: \S+ (tool_started|tool_ended) tool=(\S+) marker=(\S*) instance=(\S+)(?: outcome=(\w+))?/gm)]
    .map((m) => ({ at: Date.parse(m[1]), kind: m[2], tool: m[3], marker: m[4], instance: m[5], outcome: m[6] }));
}

/** Every az command of the automatic run, for -DryRun and the README (one source: the code that runs them). */
export function planCommands({ resourceGroup, app, revision = '<latest-revision>' }) {
  const id = ['-g', resourceGroup, '-n', app];
  return [
    { when: 'read-only, start', args: ['containerapp', 'show', ...id, '--query', SHOW_QUERY, '-o', 'json'] },
    { when: 'read-only, start and recovery checks', args: ['containerapp', 'replica', 'list', ...id, '--query', '[].name', '-o', 'tsv'] },
    { when: 'CHANGES the environment: failure scenario "revision restart"', args: ['containerapp', 'revision', 'restart', ...id, '--revision', revision] },
  ];
}
export const SHOW_QUERY = '{revision:properties.latestRevisionName,min:properties.template.scale.minReplicas,max:properties.template.scale.maxReplicas,grace:properties.template.terminationGracePeriodSeconds}';

// ---- az commands with their results ----------------------------------------------------------------------------------
export function makeCli({ resourceGroup, app, baseUrl }, run = runAz) {
  const id = ['-g', resourceGroup, '-n', app];
  const ok = (r, what) => { if (r.code !== 0) throw new Error(`az ${what} failed (exit ${r.code}): ${failText(r)}`); return r.out; };
  return {
    replicas: () => parseReplicas(ok(run(['containerapp', 'replica', 'list', ...id, '--query', '[].name', '-o', 'tsv']), 'containerapp replica list')),
    show() {
      const o = JSON.parse(ok(run(['containerapp', 'show', ...id, '--query', SHOW_QUERY, '-o', 'json']), 'containerapp show').replace(/^[^{]*/, ''));
      return { revision: o.revision, min: Number(o.min), max: Number(o.max), grace: Number(o.grace) };
    },
    restartRevision(revision) { ok(run(['containerapp', 'revision', 'restart', ...id, '--revision', revision]), 'containerapp revision restart'); },
    async ready(timeoutMs = 15000) {
      try { const r = await fetch(`${baseUrl}/health/ready`, { signal: AbortSignal.timeout(timeoutMs) }); return r.status; } catch { return 0; }
    },
    async waitReady(seconds) {
      const until = Date.now() + seconds * 1000;
      while (Date.now() < until) { if ((await this.ready()) === 200) return true; await sleep(5000); }
      return false;
    },
    /** Polls the replica list until the predicate holds; returns the list, or null on timeout. */
    async waitReplicas(pred, seconds, pollMs = 5000) {
      const until = Date.now() + seconds * 1000;
      let list = [];
      while (Date.now() < until) {
        try { list = this.replicas(); if (pred(list)) return list; } catch { /* a transient az error: try again */ }
        await sleep(pollMs);
      }
      return null;
    },
  };
}

// ---- the provider -----------------------------------------------------------------------------------------------------
export function createAzureProvider(state, log, { run = runAz, db = createTaskDb(state.azure), wait = {} } = {}) {
  const a = state.azure;
  const cli = makeCli(a, run);
  return {
    kind: 'azure',
    label: `azure ${a.env}`,
    sessionTimeoutMs: 9 * 60 * 1000,
    cli,
    db,
    /** Measures the database clock and starts collecting the names of the instances. */
    start() {
      try { log(`task database: its clock is ${db.clockOffsetMs()} ms ahead of this machine`); }
      catch (error) { log(`task database: ${error.message}`); }
      db.watch(10000, log);
    },
    /** The checks that the server log gives locally, judged from the task database. Returns { checks, notChecked }. */
    async judge(sessions, records) {
      await db.stop();
      return judgeFromDatabase(db, sessions, records, wait);
    },
  };
}

// ---- command line: node azure.mjs plan <resourceGroup> <app> ------------------------------------------------------------
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url) && process.argv[2] === 'plan') {
  const [, , , resourceGroup, app] = process.argv;
  for (const c of planCommands({ resourceGroup, app })) console.log(`  [${c.when}]\n    az ${c.args.map((x) => (/[\s|<>(){}]/.test(x) ? `"${x}"` : x)).join(' ')}`);
}

// Failure scenarios: an instance crashes (docker kill) or is stopped (docker stop) while it runs tasks.
// The library must fail the lost tasks with a clear reason, never re-run them, keep the other instances' tasks
// going, and work normally once the instance is back. Runs after the normal scenarios, in client 1's window.
import { execFileSync, spawn } from 'node:child_process';
import { pickTool, startWork, readTasks, waitForText } from './ui.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function docker(...args) {
  try { return { ok: true, out: execFileSync('docker', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim() }; }
  catch (error) { return { ok: false, out: String(error.stderr || error.message).trim() }; }
}

/** app1 and app2 report their service names; scaled replicas report their container id. */
const containerOf = (project, instance) => (/^app\d+$/.test(instance) ? `${project}-${instance}-1` : instance);

async function waitHealthy(container, seconds) {
  const until = Date.now() + seconds * 1000;
  while (Date.now() < until) {
    if (docker('inspect', '-f', '{{.State.Health.Status}}', container).out === 'healthy') return true;
    await sleep(2000);
  }
  return false;
}

export const scenarios = [
  {
    kind: 'crash', prefix: 'fc', taskSeconds: 40, expectedReason: 'instance_dead',
    expectedMessage: /stopped responding/, detectWithinSeconds: 180,
    describe: 'an instance is killed (SIGKILL, no goodbye)',
  },
  {
    kind: 'drain', prefix: 'fd', taskSeconds: 60, expectedReason: 'drained',
    expectedMessage: /shut down before the task finished/, detectWithinSeconds: 70,
    describe: 'an instance is stopped in a planned way (drain)',
  },
];

export async function failureScenarios({ page, state, log }) {
  const checks = [];
  const add = (name, ok, detail = '') => checks.push({ name, ok: !!ok, detail });
  const assigned = state.sessions[0].assigned;          // the instance client 1 talks to: never the victim
  const placement = new Map();                          // task id -> { marker, instance }
  const records = [];                                   // for the server-log checks in run-scenario

  const refresh = async () => {
    const view = await readTasks(page);
    for (const t of view.tasks) {
      const m = t.message.match(/^(\S+): \d+\/\d+ s on (\S+)$/);
      if (m) placement.set(t.id, { marker: m[1], instance: m[2] });
    }
    return view;
  };
  const taskOf = (view, marker) => {
    const id = [...placement.entries()].find(([, p]) => p.marker === marker)?.[0];
    return id ? view.tasks.find((t) => t.id === id) : undefined;
  };

  for (const sc of scenarios) {
    const tag = `${sc.kind}`;
    log(`failure scenario "${tag}": ${sc.describe}`);
    const markers = [];
    let victim = null;

    // 1. start tasks until one of them runs on an instance other than the one client 1 talks to
    for (let batch = 1; batch <= 3 && !victim; batch++) {
      for (let i = 1; i <= 3; i++) {
        const marker = `${sc.prefix}-${batch}${i}`;
        await pickTool(page, 'work');
        await startWork(page, marker, { minSeconds: sc.taskSeconds, maxSeconds: sc.taskSeconds });
        markers.push(marker);
      }
      const until = Date.now() + 60000;
      let view;
      do { await sleep(3000); view = await refresh(); } while (Date.now() < until && !markers.every((m) => taskOf(view, m)?.message.includes(' on ')));
      const counts = new Map();
      for (const p of placement.values()) if (markers.includes(p.marker) && p.instance !== assigned) counts.set(p.instance, (counts.get(p.instance) ?? 0) + 1);
      victim = [...counts.entries()].sort((a, b) => b[1] - a[1])[0]?.[0] ?? null;
    }
    add(`${tag}: a task runs on an instance other than the client's own`, victim, victim ? `victim ${victim}` : `all ${markers.length} tasks ran on ${assigned}`);
    if (!victim) continue;
    const container = containerOf(state.project, victim);
    const victimMarkers = markers.filter((m) => [...placement.values()].some((p) => p.marker === m && p.instance === victim));
    const survivorMarkers = markers.filter((m) => !victimMarkers.includes(m));
    log(`  victim ${victim} (${container}) runs ${victimMarkers.join(', ')}; others: ${survivorMarkers.join(', ') || 'none'}`);

    // 2. the failure
    const t0 = Date.now();
    if (sc.kind === 'crash') {
      const r = docker('kill', container);
      add(`${tag}: instance ${victim} was killed`, r.ok, r.ok ? '' : r.out);
    } else {
      spawn('docker', ['stop', container], { stdio: 'ignore' });   // takes about 30 s; do not block
    }

    // 3. watch until the lost tasks have failed and the others have finished (or time is up)
    const deadline = t0 + (sc.detectWithinSeconds + 60) * 1000;
    let view;
    const failedAt = new Map();
    for (;;) {
      await sleep(4000);
      view = await refresh();
      for (const m of victimMarkers) {
        const t = taskOf(view, m);
        if (t && t.status !== 'working' && !failedAt.has(m)) failedAt.set(m, Math.round((Date.now() - t0) / 1000));
      }
      const survivorsDone = survivorMarkers.every((m) => view.results.some((r) => r.marker === m));
      if (failedAt.size === victimMarkers.length && survivorsDone) break;
      if (Date.now() > deadline) break;
    }
    for (const m of victimMarkers) {
      const t = taskOf(view, m);
      add(`${m}: lost task ends failed`, t?.status === 'failed', `status ${t?.status ?? 'unknown'} after ${failedAt.get(m) ?? '>' + Math.round((Date.now() - t0) / 1000)} s`);
      add(`${m}: reason is ${sc.expectedReason}`, t?.reason === sc.expectedReason, `reason ${t?.reason || 'none'}`);
      add(`${m}: message tells the client what happened`, sc.expectedMessage.test(t?.message ?? ''), `"${t?.message ?? ''}"`);
      add(`${m}: failure reported within ${sc.detectWithinSeconds} s`, failedAt.has(m) && failedAt.get(m) <= sc.detectWithinSeconds, `${failedAt.get(m) ?? 'never'} s`);
    }
    for (const m of survivorMarkers) {
      const res = view.results.find((r) => r.marker === m);
      add(`${m}: task on another instance is not affected and completes`, res, res ? `on ${res.instance}` : 'no result');
    }
    records.push({ kind: sc.kind, victim, victimMarkers, survivorMarkers });

    // 4. the instance comes back and the system works normally again
    if (sc.kind === 'drain') { for (let i = 0; i < 30 && docker('inspect', '-f', '{{.State.Running}}', container).out !== 'false'; i++) await sleep(2000); }
    const started = docker('start', container);
    add(`${tag}: instance ${victim} restarts`, started.ok, started.ok ? '' : started.out);
    const healthy = await waitHealthy(container, 90);
    add(`${tag}: instance ${victim} is healthy again`, healthy);
    const after = `${sc.prefix}-after`;
    await pickTool(page, 'work');
    await startWork(page, after, { minSeconds: 8, maxSeconds: 8 });
    const m = await waitForText(page, new RegExp(`work ${after} finished on (\\S+)`), 60000);
    add(`${after}: a new task completes after the instance is back`, m, m ? `on ${m[1]}` : 'no result');
    records.push({ kind: `${sc.kind}-after`, marker: after });
  }
  return { checks, records };
}

// Failure scenarios of the Azure target, in place of the local kill and stop (Azure cannot kill one replica abruptly):
//   restart  : `az containerapp revision restart`; every replica drains. Container Apps bring the new replicas up first and send the
//              stop signal to the old ones only later (45 s or more), so the long tasks are grace + 240 s long (max of the work tool:
//              600 s). They end failed with reason drained, short ones finish, none runs twice, new tasks run afterwards.
//   scale-in : not run on Azure: a scale change creates a new revision that replaces every replica (see the skipped line below).
// The records returned feed the task-database checks (placements: marker -> replica that ran it; ids: marker -> task id).
import { pickTool, startWork, readTasks, waitForText } from './ui.mjs';
import { restartTimings } from './azure.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const DRAIN_MESSAGE = /shut down before the task finished/;

function tracker(page) {
  const placement = new Map();    // task id -> { marker, instance }
  return {
    async refresh() {
      const view = await readTasks(page);
      for (const t of view.tasks) {
        const m = t.message.match(/^(\S+): \d+\/\d+ s on (\S+)$/);
        if (m) placement.set(t.id, { marker: m[1], instance: m[2] });
      }
      return view;
    },
    taskOf(view, marker) {
      const id = [...placement.entries()].find(([, p]) => p.marker === marker)?.[0];
      return id ? view.tasks.find((t) => t.id === id) : undefined;
    },
    instanceOf(marker) { return [...placement.values()].find((p) => p.marker === marker)?.instance; },
    idOf(marker) { return [...placement.entries()].find(([, p]) => p.marker === marker)?.[0]; },
  };
}

export async function azureFailureScenarios({ clients, log, cli, skip = [] }) {
  const checks = [];
  const records = [];
  const add = (name, ok, detail = '') => checks.push({ name, ok: !!ok, detail });
  const cs = clients.map((c) => ({ ...c, t: tracker(c.page) }));
  const first = cs[0];

  const startAll = async (specs) => {       // specs: (client) -> [{ marker, seconds }]
    await Promise.all(cs.map(async (c) => {
      for (const s of specs(c)) { await pickTool(c.page, 'work'); await startWork(c.page, s.marker, { minSeconds: s.seconds, maxSeconds: s.seconds }); }
    }));
  };
  const waitPlaced = async (markersOf, seconds) => {
    const until = Date.now() + seconds * 1000;
    for (;;) {
      let all = true;
      for (const c of cs) { const view = await c.t.refresh(); for (const m of markersOf(c)) if (!c.t.taskOf(view, m)?.message.includes(' on ')) all = false; }
      if (all || Date.now() > until) return all;
      await sleep(3000);
    }
  };
  const afterTask = async (marker) => {
    await pickTool(first.page, 'work');
    const known = new Set((await readTasks(first.page)).tasks.map((t) => t.id));
    await startWork(first.page, marker, { minSeconds: 8, maxSeconds: 8 });
    const m = await waitForText(first.page, new RegExp(`work ${marker} finished on (\\S+)`), 90000);
    add(`${marker}: a new task completes afterwards`, m, m ? `on ${m[1]}` : 'no result');
    const added = (await readTasks(first.page)).tasks.filter((t) => !known.has(t.id));
    records.push({ kind: `${marker}-after`, marker, id: added.length === 1 ? added[0].id : undefined });
  };
  const place = (c, m) => c.t.instanceOf(m);

  let info;
  try { info = cli.show(); } catch (error) { add('failure scenarios: the app could be read', false, error.message.split('\n')[0]); return { checks, records }; }
  const grace = info.grace || 30;
  const { drainWindow, longSeconds, canDrain, drainedWithin, delayAllowance } = restartTimings(grace);
  log(`azure app: revision ${info.revision}, min ${info.min} max ${info.max}, termination grace ${grace} s (drain window ${drainWindow} s)`);

  // ---- revision restart ---------------------------------------------------------------------------------------------
  if (!skip.includes('restart')) {
    log('failure scenario "restart": az containerapp revision restart (every replica drains)');
    const specs = (c) => [{ marker: `ar-L${c.n}`, seconds: longSeconds }, { marker: `ar-S${c.n}`, seconds: 40 }];
    await startAll(specs);
    const startedAt = Date.now();
    const placed = await waitPlaced((c) => specs(c).map((s) => s.marker), 120);
    add('restart: every task was running on a replica before the restart', placed, placed ? '' : 'a task had no replica after 120 s');
    const before = cli.replicas();
    const t0 = Date.now();
    try { cli.restartRevision(info.revision); add('restart: revision restart accepted', true, `revision ${info.revision}, ${before.length} replica(s) before`); }
    catch (error) { add('restart: revision restart accepted', false, error.message.split('\n')[0]); }
    // observe
    const deadline = t0 + (drainedWithin + 60) * 1000;
    const endedAt = new Map();
    let goneAt = null;                // seconds after the restart command when no old replica was listed any more
    for (;;) {
      await sleep(5000);
      if (goneAt === null) { try { if (!cli.replicas().some((r) => before.includes(r))) goneAt = Math.round((Date.now() - t0) / 1000); } catch { /* transient az error */ } }
      for (const c of cs) {
        const view = await c.t.refresh();
        for (const key of ['L', 'S']) {
          const m = `ar-${key}${c.n}`;
          const t = c.t.taskOf(view, m);
          const done = key === 'S' ? view.results.some((r) => r.marker === m) || (t && t.status !== 'working') : t && t.status !== 'working';
          if (done && !endedAt.has(m)) endedAt.set(m, Math.round((Date.now() - t0) / 1000));
        }
      }
      if (endedAt.size === cs.length * 2 || Date.now() > deadline) break;
    }
    const placements = {}, ids = {};
    for (const c of cs) {
      const view = await c.t.refresh();
      const lm = `ar-L${c.n}`, sm = `ar-S${c.n}`;
      placements[lm] = place(c, lm); placements[sm] = place(c, sm);
      ids[lm] = c.t.idOf(lm); ids[sm] = c.t.idOf(sm);
      const t = c.t.taskOf(view, lm);
      if (canDrain) {
        add(`${lm}: task that cannot finish in the drain window ends failed`, t?.status === 'failed', `status ${t?.status ?? 'unknown'} after ${endedAt.get(lm) ?? '>' + Math.round((Date.now() - t0) / 1000)} s`);
        add(`${lm}: reason is drained`, t?.reason === 'drained', `reason ${t?.reason || 'none'}`);
        add(`${lm}: message tells the client what happened`, DRAIN_MESSAGE.test(t?.message ?? ''), `"${t?.message ?? ''}"`);
        add(`${lm}: failure reported within ${drainedWithin} s of the restart (${delayAllowance} s stop delay + drain window ${drainWindow} s + 60 s)`, endedAt.has(lm) && endedAt.get(lm) <= drainedWithin, `${endedAt.get(lm) ?? 'never'} s`);
        log(`  info ${lm}: ran about ${endedAt.has(lm) ? endedAt.get(lm) + Math.round((t0 - startedAt) / 1000) : 'unknown'} s (task length ${longSeconds} s)`);
      } else add(`${lm}: drain expectation`, true, `skipped: the grace period ${grace} s leaves no task length (max 600 s) that clearly outlasts the stop delay and the drain window`);
      const res = view.results.find((r) => r.marker === sm);
      add(`${sm}: short task finishes during the drain`, res, res ? `on ${res.instance}` : `status ${c.t.taskOf(view, sm)?.status ?? 'unknown'}, no result`);
    }
    log(`  info: the old replicas were gone ${goneAt === null ? 'not within the observation time' : `${goneAt} s after the restart command`} (the stop signal reaches them late, which delays the drain window)`);
    records.push({ kind: 'restart', canDrain, victimMarkers: Object.keys(placements).filter((m) => placements[m]), placements, ids });
    // recovery: every old replica replaced, same number again, ready through the ingress
    const after = await cli.waitReplicas((l) => l.length >= Math.max(1, before.length) && !l.some((r) => before.includes(r)), 600);
    add('restart: the old replicas were replaced and the same number runs again', after, after ? `${after.length} replica(s): ${after.join(', ')}` : `still: ${(cli.replicas() || []).join(', ')}`);
    const ready = await cli.waitReady(300);
    add('restart: /health/ready answers 200 through the ingress', ready, ready ? '' : `last status ${await cli.ready()}`);
    if (ready) await afterTask('ar-after');
  }

  // ---- scale-in by one: not run on Azure -----------------------------------------------------------------------------------
  const reason = 'a scale change creates a new revision that replaces every replica, so scale-in by exactly one replica cannot be provoked from the Azure CLI; the restart scenario already covers a planned stop of every replica';
  log(`failure scenario "scalein": skipped: ${reason}`);
  add('scale-in: skipped', true, `skipped: ${reason}`);
  return { checks, records };
}

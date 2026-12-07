// Tests of the Azure target code with a fake az (no Azure access). Run: node --test eng/inspector-e2e/tests/azure.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {
  parseReplicas, diffReplicas, identifyVictims, parseEvents,
  quoteArg, restartTimings, runAz, resolveAz, failText, planCommands, makeCli, createAzureProvider, SHOW_QUERY,
} from '../azure.mjs';
import {
  helperArgs, parseHelperOutput, runHelper, createTaskDb, taskIdOf, buildExpectations, resultOf, instanceInResult,
  judgeTasks, judgeFromDatabase, NOT_CHECKED, notCheckedLine,
} from '../azure-db.mjs';

test('replica discovery parsing', () => {
  assert.deepEqual(parseReplicas('ca-sample--a-1\r\nca-sample--a-2\n\n WARNING: x\n'), ['ca-sample--a-1', 'ca-sample--a-2']);
  assert.deepEqual(parseReplicas(''), []);
});

test('victim identification from two replica lists', () => {
  const before = ['r1', 'r2', 'r3'];
  assert.deepEqual(identifyVictims(before, ['r1', 'r3']), ['r2']);
  assert.deepEqual(diffReplicas(before, ['r1', 'r3', 'r9']), { removed: ['r2'], added: ['r9'], kept: ['r1', 'r3'] });
  assert.deepEqual(identifyVictims(before, ['x', 'y']), before);        // a revision restart replaces all
  assert.deepEqual(identifyVictims(before, before), []);
});

test('parseEvents reads the tool lines of the server log (local target)', () => {
  const text = [
    '2026-12-04T17:00:00.100Z info: McpTasks.Sample.Server.Tools[0] tool_started tool=work marker=s1-t1 instance=app1',
    '2026-12-04T17:00:05.100Z info: McpTasks.Sample.Server.Tools[0] tool_tick tool=work marker=s1-t1 instance=app1 second=5',
    '2026-12-04T17:01:00.000Z info: McpTasks.Sample.Server.Tools[0] tool_ended tool=work marker=s1-t1 instance=app1 outcome=completed',
  ].join('\n');
  assert.deepEqual(parseEvents(text).map((e) => [e.kind, e.marker, e.instance, e.outcome]), [['tool_started', 's1-t1', 'app1', undefined], ['tool_ended', 's1-t1', 'app1', 'completed']]);
});

test('restartTimings: long task, drain window and deadline', () => {
  assert.deepEqual(restartTimings(330), { drainWindow: 315, longSeconds: 570, delayAllowance: 240, canDrain: true, drainedWithin: 615 });
  assert.equal(restartTimings(30).longSeconds, 270);
  assert.equal(restartTimings(30).drainedWithin, 240 + 15 + 60);
  const big = restartTimings(480);                     // capped at the work tool maximum 600 s: margin 600 - 465 = 135 s
  assert.equal(big.longSeconds, 600); assert.equal(big.canDrain, true);
  assert.equal(restartTimings(600).canDrain, false);   // 600 - 585 = 15 s: cannot clearly outlast the drain window
});

test('planCommands: only the revision restart changes Azure', () => {
  const plan = planCommands({ resourceGroup: 'rg', app: 'ca-sample' });
  const changing = plan.filter((c) => /CHANGES/.test(c.when)).map((c) => c.args.slice(0, c.args[1] === 'revision' ? 3 : 2).join(' '));
  assert.deepEqual(changing, ['containerapp revision restart']);
  assert.ok(plan.filter((c) => !/CHANGES/.test(c.when)).every((c) => /^containerapp (show|replica)/.test(c.args.slice(0, 3).join(' '))));
  assert.ok(plan.every((c) => c.args[0] === 'containerapp'), 'no other service is asked');
});

test('quoteArg', () => {
  assert.equal(quoteArg('rg-x'), 'rg-x');
  assert.equal(quoteArg('a | b'), '"a | b"');
  assert.throws(() => quoteArg('a"b'));
  assert.throws(() => quoteArg('50%'));
});

// ---- a fake az.cmd on the PATH: arguments must arrive intact through cmd.exe; failures print to stdout ----------------
const win = process.platform === 'win32';
test('runAz resolves az.cmd from the PATH, passes pipes and quotes intact, and reports stdout of a failure', { skip: !win && 'Windows only (az.cmd)' }, () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'fakeaz-'));
  fs.writeFileSync(path.join(dir, 'fake.js'), `
    const a = process.argv.slice(2);
    if (a[0] === 'broken') { console.log('Failed to load python executable.'); process.exit(1); }
    console.log(JSON.stringify(a));`);
  fs.writeFileSync(path.join(dir, 'az.cmd'), '@echo off\r\nnode "%~dp0fake.js" %*\r\n');
  const saved = process.env.PATH;
  process.env.PATH = `${dir};${saved}`;
  try {
    assert.equal(resolveAz(), path.join(dir, 'az.cmd'));
    const args = ['containerapp', 'show', '--query', "a | b 'c' <d>"];
    const r = runAz(args);
    assert.equal(r.code, 0, r.err);
    assert.deepEqual(JSON.parse(r.out), args);
    const m = runAz(['containerapp', 'show', '--query', SHOW_QUERY, '-o', 'json']);
    assert.deepEqual(JSON.parse(m.out).slice(3, 4), [SHOW_QUERY]);
    const bad = runAz(['broken']);
    assert.equal(bad.code, 1);
    assert.equal(bad.err, '');
    assert.match(failText(bad), /Failed to load python executable/);
  } finally { process.env.PATH = saved; fs.rmSync(dir, { recursive: true, force: true }); }
});

// ---- cli and provider against an injected az -----------------------------------------------------------------------------------
const state = { target: 'azure', azure: { env: 'dev1', resourceGroup: 'rg', app: 'ca-sample', baseUrl: 'https://x.invalid', secretsFile: 'C:/x/azure-env-dev1.json' } };

test('cli: replicas, show, and error text from stdout', () => {
  const calls = [];
  const run = (args) => {
    calls.push(args.join(' '));
    if (args[1] === 'replica') return { code: 0, out: 'r1\nr2\n', err: '' };
    if (args[1] === 'show') return { code: 0, out: '{"revision":"ca-sample--z","min":2,"max":4,"grace":330}', err: '' };
    return { code: 1, out: 'Failed to load python executable.', err: '' };
  };
  const cli = makeCli(state.azure, run);
  assert.deepEqual(cli.replicas(), ['r1', 'r2']);
  assert.deepEqual(cli.show(), { revision: 'ca-sample--z', min: 2, max: 4, grace: 330 });
  assert.throws(() => cli.restartRevision('rev'), /revision restart failed/);
  assert.equal(calls[2], 'containerapp revision restart -g rg -n ca-sample --revision rev');
});

// ---- the task database: fixtures in the shape task-db.ps1 prints -------------------------------------------------------------
const hex = (n) => n.toString(16).padStart(32, '0');
const R1 = 'ca-sample--a-1', R2 = 'ca-sample--a-2';
const I1 = hex(0xa1), I2 = hex(0xa2);
const END = Date.UTC(2026, 11, 5, 14, 0, 0);
const stored = (text, isError) => JSON.stringify({ content: [{ type: 'text', text }], ...(isError ? { isError: true } : {}) });
const row = (n, over = {}) => ({ place: 'finished', taskId: hex(n), owner: 'client-1', instanceId: I1, instance: R1, tool: 'work', status: 'completed', reason: '', message: '', endedAtMs: END, result: null, ...over });
const work = (marker, name) => stored(`work ${marker} finished on ${name}: planned 60 s, ran 60 s, started a, ended b`);

const session = {
  n: 1, owner: 'client-1', markers: ['s1-t1'],
  timeline: [{ at: 1, tasks: [{ id: hex(1), status: 'working', message: `s1-t1: 5/60 s on ${R1}` }] }],
  final: { tasks: [], results: [{ marker: 's1-t1', instance: R1 }] },
  quickInfo: {
    markers: { cancel: 's1-cancel', answer: 's1-answer', decline: 's1-decline', dialogcancel: 's1-dialogcancel', fail: 's1-fail', big: 's1-big' },
    taskIds: { cancel: hex(2), answer: hex(3), decline: hex(4), dialogcancel: hex(5), fail: hex(6), big: hex(7) },
    cancelClickedAt: END - 3000 - 500,       // this machine's clock is 3 s behind the database clock
  },
};
const records = [
  { kind: 'restart', canDrain: true, victimMarkers: ['ar-L1', 'ar-S1'], placements: { 'ar-L1': R2, 'ar-S1': R2 }, ids: { 'ar-L1': hex(8), 'ar-S1': hex(9) } },
  { kind: 'ar-after-after', marker: 'ar-after', id: hex(10) },
];
const goodRows = () => [
  row(1, { result: work('s1-t1', R1) }),
  row(2, { status: 'cancelled' }),
  row(3, { tool: 'ask', result: stored(`answer '42-s1' received on ${R1}; marker=s1-answer`) }),
  row(4, { tool: 'ask', result: stored(`no answer (decline) on ${R1}; marker=s1-decline`) }),
  row(5, { tool: 'ask', status: 'cancelled' }),
  row(6, { tool: 'fail', result: stored(`An error occurred invoking 'fail': fail was asked to fail on ${R1}; marker=s1-fail`, true) }),
  row(7, { tool: 'big', result: stored('The tool result was too large: the limit is 1048576 bytes.', true) }),
  row(8, { instanceId: I2, instance: null, status: 'failed', reason: 'drained', message: 'The server shut down before the task finished.' }),
  row(9, { instanceId: I2, instance: null, result: work('ar-S1', R2) }),
  row(10, { result: work('ar-after', R1) }),
];
const names = new Map([[I1, R1], [I2, R2]]);
const judge = (rows, over = {}) => judgeTasks({ expected: buildExpectations([session], records), rows, names, clockOffsetMs: 3000, ...over });
const failed = (checks) => checks.filter((c) => !c.ok).map((c) => c.name);

test('database checks: a good run passes, with one check per claim', () => {
  const checks = judge(goodRows());
  assert.deepEqual(failed(checks), []);
  assert.ok(checks.every((c) => /\(database( clock)?\)$/.test(c.name)));
  assert.ok(checks.some((c) => /^s1-t1: ran as one task on one instance and ended completed/.test(c.name)));
  assert.ok(checks.some((c) => /^s1-cancel: recorded cancelled within 20 s/.test(c.name) && c.detail.startsWith('0.5 s')));
  assert.ok(checks.some((c) => /^ar-L1: lost task was not re-run/.test(c.name)));
  assert.equal(checks.filter((c) => /result names the instance/.test(c.name)).length, 5);   // s1-t1, answer, decline, fail, ar-after
  assert.ok(!checks.some((c) => /\blogs?\b|progress|error line|crash/i.test(c.name)));
});

test('database checks fail on a second row, a still active task, a wrong outcome, instance or owner', () => {
  const change = (n, over) => goodRows().map((r) => (r.taskId === hex(n) ? { ...r, ...over } : r));
  const one = (rows, pattern) => { const f = failed(judge(rows)); assert.equal(f.length >= 1 && f.every((x) => pattern.test(x)), true, f.join(' | ')); };
  one([...goodRows(), row(1, { place: 'active', status: 'working' })], /^s1-t1:/);
  one(goodRows().filter((r) => r.taskId !== hex(1)), /^s1-t1:/);
  one(change(1, { instanceId: I2 }), /^s1-t1:/);
  one(change(1, { owner: 'client-2' }), /^s1-t1: ran as one task/);
  one(change(2, { status: 'completed' }), /^s1-cancel:/);
  one(change(6, { result: stored('fine', false) }), /^s1-fail:/);
  one(change(8, { reason: 'instance_dead' }), /^ar-L1: lost task/);
  one(change(8, { instanceId: I1 }), /^ar-L1: lost task/);
  one([...goodRows(), row(8, { place: 'active', status: 'queued', instanceId: null })], /^ar-L1:/);
  one(change(9, { status: 'failed', reason: 'drained' }), /^ar-S1:/);
});

test('database checks: cancel timing uses the database clock; unknown instance and missing task id fail', () => {
  const late = failed(judge(goodRows(), { clockOffsetMs: -30000 }));
  assert.deepEqual(late, ['s1-cancel: recorded cancelled within 20 s of the cancel click (database clock)']);
  const unknown = judge(goodRows(), { names: new Map([[I1, R1]]) });
  assert.ok(unknown.some((c) => !c.ok && /^ar-L1/.test(c.name) && /not seen in mcptasks\.instances/.test(c.detail)));
  const noIds = judgeTasks({ expected: buildExpectations([{ ...session, timeline: [] }]), rows: goodRows(), names, clockOffsetMs: 3000 });
  assert.ok(noIds.some((c) => !c.ok && /^s1-t1:/.test(c.name) && /task id was not seen/.test(c.detail)));
});

test('expectations: ids from progress messages; without a drain window the long task may end either way', () => {
  assert.equal(taskIdOf(session, 's1-t1'), hex(1));
  assert.equal(taskIdOf(session, 's1-t'), undefined);
  const e = buildExpectations([session], [{ ...records[0], canDrain: false }]).find((x) => x.marker === 'ar-L1');
  assert.deepEqual([e.statuses, e.reason, e.owner, e.placement], [['completed', 'failed'], undefined, 'client-1', R2]);
  assert.deepEqual(resultOf({ result: 'not json' }), { text: 'not json', isError: false });
  assert.equal(instanceInResult(`work x finished on ${R1}: planned 1 s`), R1);
  assert.equal(instanceInResult(`no answer (decline) on ${R2}; marker=m`), R2);
});

test('claims the database cannot show are listed, never passed', () => {
  assert.equal(NOT_CHECKED.length, 5);
  assert.match(notCheckedLine(NOT_CHECKED[3]), /^not checked on Azure: no unexpected errors in the server logs \(the database cannot show it\)$/);
});

const reply = (o, code = 0) => ({ code, out: `${JSON.stringify(o)}\n`, err: '' });
const action = (args) => args[args.indexOf('-Action') + 1];

test('task database: helper arguments, answers and errors', () => {
  const args = helperArgs('tasks', { secretsFile: 'f.json', taskIds: [hex(1), hex(2)] });
  assert.deepEqual(args.slice(-6), ['-Action', 'tasks', '-SecretsFile', 'f.json', '-TaskIds', `${hex(1)},${hex(2)}`]);
  assert.deepEqual(parseHelperOutput(reply({ ok: true, rows: [] })).rows, []);
  assert.throws(() => parseHelperOutput(reply({ ok: false, number: 40615, error: 'Client with IP address is not allowed' }, 1)), /SQL error 40615.*not allowed/);
  assert.throws(() => parseHelperOutput({ code: 1, out: '', err: 'boom' }), /boom/);
});

test('provider: waits for the final move, keeps instance names that disappear later, measures the clock once', async () => {
  const asked = [];
  let reads = 0, instances = [{ instanceId: I1, instance: R1 }, { instanceId: I2, instance: R2 }];
  const run = (args) => {
    asked.push(action(args));
    if (action(args) === 'clock') return reply({ ok: true, offsetMs: 3000 });
    reads++;
    const rows = goodRows().map((r) => ({ ...r, instance: null }));
    return reply({ ok: true, rows: reads === 1 ? rows.map((r) => (r.taskId === hex(1) ? { ...r, place: 'active' } : r)) : rows });
  };
  const runAsync = async () => reply({ ok: true, rows: instances });
  const db = createTaskDb({ secretsFile: 'f.json' }, { run, runAsync });
  const lines = [];
  const p = createAzureProvider(state, (m) => lines.push(m), { db, wait: { timeoutMs: 5000, pollMs: 1 } });
  p.start();
  await db.stop();
  instances = [{ instanceId: I1, instance: R1 }];            // the second replica is gone
  const result = await p.judge([session], records);
  assert.deepEqual(failed(result.checks), []);
  assert.equal(result.notChecked, NOT_CHECKED);
  assert.equal(reads, 2);
  assert.equal(asked.filter((a) => a === 'clock').length, 1);
  assert.match(lines[0], /3000 ms ahead/);
});

test('provider: a task that never makes its final move fails after the short wait; an unreadable database throws', async () => {
  const run = (args) => reply(action(args) === 'clock' ? { ok: true, offsetMs: 0 } : { ok: true, rows: [] });
  const db = createTaskDb({ secretsFile: 'f' }, { run, runAsync: async () => reply({ ok: true, rows: [] }) });
  const r = await judgeFromDatabase(db, [session], [], { timeoutMs: 20, pollMs: 1 });
  assert.ok(r.checks.every((c) => !c.ok));
  const broken = createTaskDb({ secretsFile: 'f' }, { run: () => ({ code: 1, out: '', err: 'no route' }) });
  await assert.rejects(judgeFromDatabase(broken, [session], [], { timeoutMs: 5, pollMs: 1 }), /no route/);
});

// the real helper against a server that is not there, and against unusable input: the password never appears in any output
test('task-db.ps1 never prints the password or the connection string', { skip: !win && 'Windows only (Windows PowerShell)' }, () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'taskdb-'));
  const secret = 'Sup3r-Secret-Pa55word';
  const file = (name, text) => { const f = path.join(dir, name); fs.writeFileSync(f, text); return f; };
  const withString = (s) => JSON.stringify({ adminPassword: secret, appDatabase: { connectionString: s } });
  try {
    const cases = [
      [file('down.json', withString(`Server=tcp:127.0.0.1,1;Database=x;User ID=u;Password=${secret};Connect Timeout=2`)), 'clock'],
      [file('keyword.json', withString(`Server=x;Password=a;${secret}=1`)), 'clock'],
      [file('broken.json', `{"appDatabase":{"connectionString":"Password=${secret}"`), 'clock'],
      [file('none.json', JSON.stringify({ adminPassword: secret })), 'instances'],
    ];
    for (const [secretsFile, what] of cases) {
      const r = runHelper(helperArgs(what, { secretsFile }));
      assert.equal(r.code, 1, secretsFile);
      assert.ok(!`${r.out}${r.err}`.toLowerCase().includes(secret.toLowerCase()), `password printed for ${secretsFile}`);
      assert.throws(() => parseHelperOutput(r), (e) => /task database query failed/.test(e.message) && !e.message.includes(secret));
    }
    const bad = runHelper(helperArgs('tasks', { secretsFile: cases[0][0], taskIds: ["1' OR 1=1 --"] }));
    assert.throws(() => parseHelperOutput(bad), /not 32 hex digits/);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

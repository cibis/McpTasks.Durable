// Short scenarios that run in each session before the long tasks: cancel, answer, decline, dialog cancel, fail, big.
// Each returns checks: { name, ok, detail }. The cancel click time is returned for the timing check; with trackIds (Azure target)
// also the id of the task each scenario created, as info.taskIds.
import { pickTool, waitForText, readTasks } from './ui.mjs';

const esc = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

async function runTool(page, tool, fields) {
  await pickTool(page, tool);
  for (const [name, value] of Object.entries(fields)) {
    await page.getByRole('textbox', { name, exact: true }).fill(String(value));
  }
  await page.getByRole('button', { name: 'Execute Tool' }).click();
}

export async function quickScenarios(page, n, log, shotDir = null, { trackIds = false } = {}) {
  const shot = async (name) => { if (shotDir) await page.screenshot({ path: `${shotDir}/session-${n}-${name}.png` }).catch(() => {}); };
  const checks = [];
  const info = { markers: {}, taskIds: {}, cancelClickedAt: null };
  const add = (name, ok, detail = '') => checks.push({ name, ok: !!ok, detail });
  // the id of the one task that appears on the page between before() and remember()
  const before = async () => (trackIds ? new Set((await readTasks(page)).tasks.map((t) => t.id)) : null);
  const remember = async (key, known) => {
    for (let i = 0; known && i < 10; i++) {
      const added = (await readTasks(page)).tasks.filter((t) => !known.has(t.id));
      if (added.length === 1) { info.taskIds[key] = added[0].id; return; }
      await page.waitForTimeout(1000);
    }
  };

  // 1. cancel a running task
  {
    const marker = `s${n}-cancel`;
    info.markers.cancel = marker;
    await runTool(page, 'work', { marker });
    const progress = await waitForText(page, new RegExp(`${esc(marker)}: \\d+/\\d+ s on \\S+`), 40000);
    add(`${marker}: progress seen before cancelling`, progress, progress?.[0] ?? 'none');
    const button = page.getByRole('button', { name: 'Cancel Task' });
    // remember the task by its id: a cancelled task may no longer show its progress message
    const taskId = (await readTasks(page)).tasks.find((t) => t.message.startsWith(`${marker}: `))?.id;
    if (taskId) info.taskIds.cancel = taskId;
    info.cancelClickedAt = Date.now();
    await button.first().click();
    const started = Date.now();
    let status = '';
    while (Date.now() - started < 30000) {
      const view = await readTasks(page);
      status = view.tasks.find((t) => (taskId ? t.id === taskId : t.message.startsWith(`${marker}: `)))?.status ?? '';
      if (status === 'cancelled') break;
      await page.waitForTimeout(1000);
    }
    add(`${marker}: task ends cancelled`, status === 'cancelled', `status ${status || 'unknown'} after ${Math.round((Date.now() - started) / 1000)} s`);
    await shot('cancelled');
    log(`session ${n}: cancel scenario done (${status})`);
  }

  // 2. ask answered
  {
    const marker = `s${n}-answer`;
    const answer = `42-s${n}`;
    info.markers.answer = marker;
    const known = await before();
    await runTool(page, 'ask', { question: `What is 6 times 7? (${marker})`, marker });
    await page.getByRole('button', { name: 'Submit' }).first().waitFor({ timeout: 30000 });
    await shot('question-dialog');
    const view = await readTasks(page);
    add(`${marker}: task shows input_required while waiting`, view.tasks.some((t) => t.status === 'input_required'), view.tasks.map((t) => t.status).join(','));
    await page.getByRole('textbox', { name: 'answer', exact: true }).last().fill(answer);
    await page.getByRole('button', { name: 'Submit' }).first().click();
    const m = await waitForText(page, new RegExp(`answer '${esc(answer)}' received on (\\S+); marker=${esc(marker)}`), 40000);
    add(`${marker}: result contains the answer given`, m, m ? `answered, executed on ${m[1]}` : 'no result');
    await remember('answer', known);
  }

  // 3. ask declined
  {
    const marker = `s${n}-decline`;
    info.markers.decline = marker;
    const known = await before();
    await runTool(page, 'ask', { question: `Decline me (${marker})`, marker });
    await page.getByRole('button', { name: 'Decline' }).first().waitFor({ timeout: 30000 });
    await page.getByRole('button', { name: 'Decline' }).first().click();
    const m = await waitForText(page, new RegExp(`no answer \\(decline\\) on (\\S+); marker=${esc(marker)}`), 40000);
    add(`${marker}: declined question ends with "no answer (decline)"`, m, m ? '' : 'no result');
    await remember('decline', known);
  }

  // 4. ask cancelled in the dialog
  {
    const marker = `s${n}-dialogcancel`;
    info.markers.dialogcancel = marker;
    const known = await before();
    await runTool(page, 'ask', { question: `Cancel me (${marker})`, marker });
    await page.getByRole('button', { name: 'Submit' }).first().waitFor({ timeout: 30000 });
    const cancelledBefore = (await readTasks(page)).tasks.filter((t) => t.status === 'cancelled').length;
    // the dialog has its own Cancel button, next to Decline and Submit; it cancels the whole task
    await page.getByRole('dialog').getByRole('button', { name: 'Cancel', exact: true }).first().click();
    let cancelledNow = cancelledBefore;
    const started = Date.now();
    while (Date.now() - started < 30000 && cancelledNow <= cancelledBefore) {
      await page.waitForTimeout(1000);
      cancelledNow = (await readTasks(page)).tasks.filter((t) => t.status === 'cancelled').length;
    }
    add(`${marker}: cancelling the question dialog cancels the task`, cancelledNow > cancelledBefore, `cancelled tasks ${cancelledBefore} -> ${cancelledNow}`);
    await remember('dialogcancel', known);
  }

  // 5. tool that throws
  {
    const marker = `s${n}-fail`;
    info.markers.fail = marker;
    const known = await before();
    await runTool(page, 'fail', { marker });
    const m = await waitForText(page, new RegExp(`fail was asked to fail on (\\S+); marker=${esc(marker)}`), 30000);
    add(`${marker}: tool error is returned as the task result`, m, m ? `on ${m[1]}` : 'no result');
    await remember('fail', known);
  }

  // 6. result larger than 1 MiB
  {
    const marker = `s${n}-big`;
    info.markers.big = marker;
    const known = await before();
    await runTool(page, 'big', { marker });
    const m = await waitForText(page, /The tool result was too large: the limit is 1048576 bytes/, 30000);
    add(`${marker}: oversized result is refused with a clear message`, m, m ? '' : 'no message');
    await remember('big', known);
  }

  return { checks, info };
}

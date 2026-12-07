// Helpers that drive the MCP Inspector web UI (v2.17.x, modern protocol era) with Playwright.
// Selectors are collected here so a new Inspector version needs one place to change.
import { chromium } from 'playwright';
import fs from 'node:fs';

export function readState(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, ''));
}

/** Opens a visible Chrome window for one session, placed in a grid. */
export async function openWindow(session, index, { slowMo = 0, record = null } = {}) {
  // INSPECTOR_E2E_WIDE=1: one wide window per session (used for documentation screenshots).
  const wide = process.env.INSPECTOR_E2E_WIDE === '1';
  const w = wide ? 1500 : 960;
  const h = wide ? 900 : 980;
  const col = index % 2;
  const row = Math.floor(index / 2);
  // Default: the installed Google Chrome. INSPECTOR_E2E_BROWSER=chromium uses Playwright's own Chromium
  // (install it first with: node node_modules/playwright/cli.js install chromium).
  const channel = process.env.INSPECTOR_E2E_BROWSER === 'chromium' ? undefined : (process.env.INSPECTOR_E2E_BROWSER || 'chrome');
  const browser = await chromium.launch({
    channel,
    headless: false,
    slowMo,
    args: [`--window-position=${col * (w + 8)},${row * 60}`, `--window-size=${w},${h}`],
  });
  const context = await browser.newContext({
    viewport: { width: w - 20, height: h - 140 },
    ...(record ? { recordVideo: { dir: record, size: { width: 960, height: 840 } } } : {}),
  });
  if (record) await context.tracing.start({ screenshots: true, snapshots: false });
  const page = await context.newPage();
  return { browser, context, page };
}

/** Opens the Inspector, switches the assigned server on and waits until it is connected. */
export async function connect(page, session) {
  await page.goto(session.url);
  await page.waitForTimeout(2500);
  const toggle = page.getByRole('switch', { name: new RegExp(`Connect or disconnect "${session.assigned}"`) });
  await toggle.click({ force: true });
  await page.getByText('Connected', { exact: false }).first().waitFor({ timeout: 30000 });
  await page.waitForTimeout(800);
}

/** Opens the Tools view and shows the form of the work tool (resets it if it is already shown). */
export async function showWorkForm(page, { firstTime = false } = {}) {
  if (firstTime) {
    await page.getByText('Tools', { exact: true }).first().click();
    await page.waitForTimeout(1200);
  } else {
    await page.getByRole('button', { name: 'sleep', exact: true }).click();
    await page.waitForTimeout(500);
  }
  await page.getByRole('button', { name: 'work', exact: true }).click();
  await page.getByRole('button', { name: 'Execute Tool' }).waitFor({ timeout: 15000 });
}

/** Shows the form of any tool (selects another tool first so the form is reset). */
export async function pickTool(page, tool) {
  await page.getByRole('button', { name: tool === 'sleep' ? 'big' : 'sleep', exact: true }).click();
  await page.waitForTimeout(400);
  await page.getByRole('button', { name: tool, exact: true }).click();
  await page.getByRole('button', { name: 'Execute Tool' }).waitFor({ timeout: 15000 });
}

/** Waits until the page text matches the pattern; returns the match or null on timeout. */
export async function waitForText(page, pattern, timeoutMs = 30000) {
  const source = pattern.source;
  const flags = pattern.flags;
  try {
    await page.waitForFunction(([s, f]) => new RegExp(s, f).test(document.body.innerText), [source, flags], { timeout: timeoutMs, polling: 500 });
  } catch { return null; }
  const text = await page.evaluate(() => document.body.innerText);
  return text.match(pattern);
}

/** Starts one task: fills the marker (and optionally the duration range) and presses Execute. */
export async function startWork(page, marker, { minSeconds = null, maxSeconds = null } = {}) {
  await page.getByRole('textbox', { name: 'marker', exact: true }).fill(marker);
  if (minSeconds !== null) await page.getByRole('textbox', { name: 'minSeconds', exact: true }).fill(String(minSeconds));
  if (maxSeconds !== null) await page.getByRole('textbox', { name: 'maxSeconds', exact: true }).fill(String(maxSeconds));
  await page.getByRole('button', { name: 'Execute Tool' }).click();
  await page.waitForTimeout(1500);
}

/** Reads everything the page shows about tasks: id, status, status message; and finished results. */
export async function readTasks(page) {
  const text = (await page.evaluate(() => document.body.innerText)).replace(/\r/g, '');
  const tasks = new Map();
  const parts = text.split(/"taskId":\s*"/).slice(1);
  for (const part of parts) {
    const id = part.match(/^([0-9a-f]+)/)?.[1];
    if (!id) continue;
    const status = part.match(/"status":\s*"(\w+)"/)?.[1] ?? '';
    const message = part.slice(0, 600).match(/"statusMessage":\s*"([^"]*)"/)?.[1] ?? '';
    const reason = part.slice(0, 1500).match(/"reason":\s*"(\w+)"/)?.[1] ?? '';   // why the library failed the task, e.g. instance_dead
    const current = tasks.get(id) ?? { id, status: '', message: '', reason: '' };
    // the page shows each task twice (details, then the raw payload with an older status): keep the first values seen
    tasks.set(id, { id, status: current.status || status, message: current.message || message, reason: current.reason || reason });
  }
  const found = [...text.matchAll(/work (\S+) finished on (\S+): planned (\d+) s, ran (\d+) s, started (\S+), ended (\S+)/g)].map((m) => ({
    marker: m[1], instance: m[2], planned: Number(m[3]), ran: Number(m[4]), started: m[5], ended: m[6],
  }));
  // the page shows a result in the history and in the details: keep one per marker + start time
  const results = [...new Map(found.map((r) => [`${r.marker}|${r.started}`, r])).values()];
  return { tasks: [...tasks.values()], results, active: text.match(/Active \((\d+)\)/)?.[1] ?? '0', completed: text.match(/Completed \((\d+)\)/)?.[1] ?? '0', text };
}

#!/usr/bin/env node
// Module scope for Claude Code sessions. Two modes:
//   node scope.mjs brief   SessionStart: tells Claude which module it is in and where to start.
//   node scope.mjs guard   PreToolUse:   enforces write ownership and black-box test reads.
//
// The scope is the subagent's name when it is a module id (.claude/agents/<module>.md); otherwise
// it comes from the environment variable named in modules.json (MCPTASKS_MODULE):
//   unset      repo-level session: may read everything, may write only files no module owns
//   <module>   may write only that module's paths (+ shared paths)
//   *          maintainer override: no enforcement
// Test modules (kind "test") additionally cannot read implementation (blackBox.hidden).
//
// Deliberately simple and fail-open: on any internal error the tool call is allowed.
// Bash and PowerShell are checked only heuristically for black-box reads; it is guidance, not a sandbox.

import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const manifest = JSON.parse(readFileSync(path.join(here, '..', 'modules.json'), 'utf8'));
const root = path.resolve(process.env.CLAUDE_PROJECT_DIR || path.join(here, '..', '..'));
let scope = (process.env[manifest.envVar] || '').trim();
const modules = manifest.modules;
const mode = process.argv[2];

// ---------- glob helpers ----------
const cache = new Map();
function globToRegExp(glob) {
  if (cache.has(glob)) return cache.get(glob);
  let re = '';
  for (let i = 0; i < glob.length; i++) {
    const c = glob[i];
    if (c === '*') {
      if (glob[i + 1] === '*') {
        i++;
        if (glob[i + 1] === '/') { i++; re += '(?:.*/)?'; } else { re += '.*'; }
      } else re += '[^/]*';
    } else if (c === '?') re += '[^/]';
    else re += c.replace(/[.+^${}()|[\]\\]/g, '\\$&');
  }
  const rx = new RegExp('^' + re + '$');
  cache.set(glob, rx);
  return rx;
}
const matchesAny = (rel, globs = []) => globs.some((g) => globToRegExp(g).test(rel));

// Repo-relative, forward-slash path; null when outside the repo.
function toRel(p, cwd) {
  if (!p || typeof p !== 'string') return null;
  const abs = path.resolve(cwd || root, p.replace(/^["']|["']$/g, ''));
  const rel = path.relative(root, abs);
  if (rel.startsWith('..') || path.isAbsolute(rel)) return null;
  return rel.split(path.sep).join('/');
}

const ownerOf = (rel) => Object.keys(modules).find((id) => matchesAny(rel, modules[id].owns));
const isShared = (rel) => matchesAny(rel, manifest.shared);

function isHiddenFor(mod, rel) {
  if (!mod || mod.kind !== 'test' || rel === null) return false;
  if (matchesAny(rel, mod.owns)) return false;
  const bb = manifest.blackBox;
  return matchesAny(rel, bb.hidden) && !matchesAny(rel, bb.visible);
}
// A search path is hidden if a file directly inside it would be hidden. The repo root always is,
// because it contains src/. Works for file paths too (the probe inherits the file's visibility).
const isHiddenDirFor = (mod, rel) =>
  rel !== null && (rel === '' || isHiddenFor(mod, `${rel}/__probe__`));

const deny = (msg) => { process.stderr.write(`[scope:${scope || 'repo'}] ${msg}\n`); process.exit(2); };
const allow = () => process.exit(0);

// ---------- brief (SessionStart) ----------
function openRequestsFor(id) {
  try {
    const dir = path.join(root, 'docs', 'change-requests');
    return readdirSync(dir)
      .filter((f) => f.startsWith(`${id}--`) && f.endsWith('.md'))
      .filter((f) => /\*\*Status:\*\*\s*(open|accepted)/i.test(readFileSync(path.join(dir, f), 'utf8')))
      .map((f) => `docs/change-requests/${f}`);
  } catch { return []; }
}

function brief() {
  const list = Object.entries(modules)
    .map(([id, m]) => `  ${id.padEnd(14)} ${m.kind.padEnd(15)} ${m.summary}`)
    .join('\n');
  const out = [];
  if (scope === manifest.overrideValue) {
    out.push(`[McpTasks] Maintainer override (${manifest.envVar}=*): no path enforcement.`,
      'Still respect the ownership rules in CLAUDE.md; prefer module sessions for module work.');
  } else if (!scope) {
    const repoReqs = openRequestsFor('repo');
    out.push(`[McpTasks] Repo-level session (${manifest.envVar} is not set).`,
      'You may read everything. You may edit only repo-level files (owned by no module): build files,',
      '.claude/, docs/architecture/, docs/decisions/, root docs, plus docs/change-requests/.',
      'Module files are read-only here. To work on a module, ask the user to restart with',
      `${manifest.envVar}=<module>. Modules:`, list);
    if (repoReqs.length) out.push('Open change requests for repo:', ...repoReqs.map((r) => `  ${r}`));
  } else if (!modules[scope]) {
    out.push(`[McpTasks] Unknown module "${scope}" in ${manifest.envVar}. All writes will be refused.`,
      'Valid modules:', list);
  } else {
    const m = modules[scope];
    out.push(`[McpTasks] Module session: ${scope} (${m.kind}) — ${m.summary}`,
      `Start by reading ${m.start}. Load nothing else until the task needs it.`,
      'You may edit only:', ...m.owns.map((g) => `  ${g}`), ...manifest.shared.map((g) => `  ${g} (shared)`),
      'Other modules: use only their Contracts/ folders. Anything you do not own → contract-change skill.');
    if (m.kind === 'test') {
      out.push('Black-box session: implementation under src/ and samples/ is hidden. Work from docs/specs/,',
        'Contracts/ folders, PublicAPI.*.txt and docs/. Use the spec-to-tests skill.');
    }
    const reqs = openRequestsFor(scope);
    if (reqs.length) out.push('Open change requests addressed to you:', ...reqs.map((r) => `  ${r}`));
  }
  process.stdout.write(out.join('\n') + '\n');
}

// ---------- guard (PreToolUse) ----------
const WRITE_TOOLS = new Set(['Edit', 'Write', 'MultiEdit', 'NotebookEdit']);
const BASH_READERS = /(^|[\s;&|(`])(cat|head|tail|less|more|bat|grep|egrep|fgrep|rg|ag|sed|awk|strings|xxd|od|nl|type|Get-Content|gc|Select-String|sls|findstr|git\s+(show|diff|log|blame|grep))\b/i;

function guard(input) {
  // A module subagent is scoped to its own module, whatever the session's scope is.
  if (input.agent_type && Object.hasOwn(manifest.modules, input.agent_type)) scope = input.agent_type;
  if (scope === manifest.overrideValue) allow();
  const tool = input.tool_name;
  const ti = input.tool_input || {};
  const cwd = input.cwd || root;
  const mod = scope ? modules[scope] : null;

  if (WRITE_TOOLS.has(tool)) {
    const rel = toRel(ti.file_path || ti.notebook_path, cwd);
    if (rel === null || isShared(rel)) allow();
    if (scope && !mod) deny(`Unknown module "${scope}". Valid: ${Object.keys(modules).join(', ')}.`);
    const owner = ownerOf(rel);
    if (!scope) {
      if (!owner) allow();
      deny(`${rel} is owned by module "${owner}". Module files are read-only in a repo-level session. ` +
        `Ask the user to start a session with ${manifest.envVar}=${owner}, or file a change request ` +
        `in docs/change-requests/ (contract-change skill).`);
    }
    if (owner === scope) allow();
    if (owner) {
      deny(`${rel} is owned by module "${owner}", not "${scope}". Do not edit it. If you need a change, ` +
        `use the contract-change skill to write docs/change-requests/${owner}--<slug>.md.`);
    }
    deny(`${rel} is a repo-level file. Edit it in a repo-level session, or file ` +
      `docs/change-requests/repo--<slug>.md.`);
  }

  if (!mod || mod.kind !== 'test') allow();
  const hint = 'Black-box test session: implementation is hidden. Work from docs/specs/, the ' +
    'Contracts/ folders and PublicAPI.*.txt. If the spec is not enough to write the test, file a ' +
    'change request to the spec owner instead of reading the code.';

  if (tool === 'Read') {
    const rel = toRel(ti.file_path, cwd);
    if (isHiddenFor(mod, rel)) deny(`${rel} is hidden. ${hint}`);
    allow();
  }
  if (tool === 'Grep') {
    const rel = ti.path ? toRel(ti.path, cwd) : toRel('.', cwd);
    if (isHiddenDirFor(mod, rel)) {
      deny(`Grep over "${rel || '.'}" would search hidden implementation. Pass a path such as ` +
        `docs/, tests/ or a Contracts/ folder. ${hint}`);
    }
    allow();
  }
  if (tool === 'Bash' || tool === 'PowerShell') {
    const cmd = String(ti.command || '');
    if (!BASH_READERS.test(cmd)) allow();
    // PowerShell uses backslashes and quotes around paths.
    const text = tool === 'PowerShell' ? cmd.replace(/\\/g, '/') : cmd;
    const tokens = text.split(/[\s;&|()<>`"',]+/).filter((t) => /(^|\/)(src|samples)(\/|$)/.test(t));
    for (const t of tokens) {
      const rel = toRel(t.replace(/^\.\//, ''), cwd);
      if (rel !== null && (isHiddenFor(mod, rel) || isHiddenDirFor(mod, rel))) {
        deny(`This command reads hidden implementation (${t}). ${hint}`);
      }
    }
    allow();
  }
  allow();
}

try {
  if (mode === 'brief') brief();
  else if (mode === 'guard') guard(JSON.parse(readFileSync(0, 'utf8') || '{}'));
  else process.stderr.write('usage: scope.mjs brief|guard\n');
} catch (err) {
  // Fail open: a broken guard must never block work.
  process.stderr.write(`[scope] internal error, allowing: ${err?.message || err}\n`);
  process.exit(0);
}

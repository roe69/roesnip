'use strict';
// PostToolUse(Bash) after a `git commit`: name the playbook(s) that cover the committed files, so
// the session that just worked there fixes the skill while it still knows what was missing.
// One short note, never a block; once per skill and per commit in a session. Shipped files no
// skill names are listed too, so coverage grows. Fails open.

const { execFileSync } = require('child_process');
const lib = require('../tools/lib.cjs');

function main() {
  const data = lib.stdinJson();
  if (!/\bgit\b[^|;&]*\bcommit\b/.test(String((data.tool_input || {}).command || ''))) return;
  const out = execFileSync('git', ['log', '-1', '--format=%H %ct', '--name-only'], { cwd: lib.REPO, encoding: 'utf8', timeout: 8000 }).split('\n');
  const [sha, ct] = out[0].split(' ');
  if (Date.now() / 1000 - Number(ct) > 90) return;      // the commit failed: HEAD is older work
  const state = lib.loadState('nudge', data.session_id, { shas: [], skills: [] });
  if (state.shas.includes(sha)) return;
  state.shas.push(sha);
  const map = lib.skillPaths(), owners = new Map(), uncovered = new Set();
  for (const f of out.slice(1).filter(Boolean)) {
    const hits = lib.skillsFor(f, map);
    if (!hits.length) { if (/^(src|helpers|tools)\//.test(f)) uncovered.add(f.split('/').slice(0, -1).join('/')); continue; }
    const top = hits.filter(h => h.depth === hits[0].depth);
    if (top.length > 2) continue;                        // a shared file names no one playbook
    for (const h of top) if (!state.skills.includes(h.name)) { if (!owners.has(h.name)) owners.set(h.name, []); owners.get(h.name).push(f); }
  }
  state.skills.push(...owners.keys());
  lib.saveState('nudge', data.session_id, state);
  let msg = '';
  if (owners.size) {
    msg = 'Playbook check (one line, then carry on): ' + [...owners].map(([n, fs]) => `\`${n}\` covers ${fs.slice(0, 3).join(', ')}${fs.length > 3 ? ' ...' : ''}`).join('; ')
      + '. If this work needed a search, a path or a trap the skill did not give you, or a line in it was wrong, fix .claude/skills/<skill>/SKILL.md now: one line per fact, and delete what it replaces.';
  }
  if (uncovered.size) msg += ` No playbook names ${[...uncovered].slice(0, 3).join(', ')}: add the path to the skill that should own it.`;
  lib.hookNote('PostToolUse', msg.trim());
}

try { main(); } catch {}

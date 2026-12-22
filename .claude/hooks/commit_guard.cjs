'use strict';
// Repository rule: a turn does not end with its own work uncommitted.
//
// UserPromptSubmit (--snapshot): the first time a session prompts, note which files are already
//   changed in this checkout (and their content), so work that was there before is not blamed on it.
// Stop: the files this session changed (Edit/Write/MultiEdit/NotebookEdit calls in its transcript,
//   plus anything that became changed since its snapshot, which catches edits made by shell
//   commands) that git still shows as changed -> block once, naming them and how to commit.
// stop_hook_active lets the second stop through, so a deliberate "left uncommitted because ..."
// never loops. Fails open.

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { execFileSync } = require('child_process');
const lib = require('../tools/lib.cjs');

const git = (...args) => execFileSync('git', args, { cwd: lib.REPO, encoding: 'utf8', timeout: 10000, stdio: ['ignore', 'pipe', 'ignore'] });
const hash = rel => { try { return crypto.createHash('sha1').update(fs.readFileSync(path.join(lib.REPO, rel))).digest('hex'); } catch { return 'gone'; } };
// Paths git shows as changed or untracked (ignored and excluded files never show).
function changed() {
  const out = new Map();
  for (const line of git('status', '--porcelain', '-z', '--untracked-files=all').split('\0')) {
    if (line.length < 4) continue;
    const rel = line.slice(3);
    out.set(rel, hash(rel));
  }
  return out;
}
// Files the session's own edit tools wrote, relative to this checkout.
function toolEdits(transcript) {
  const out = new Set();
  let text = ''; try { text = fs.readFileSync(transcript, 'utf8'); } catch { return out; }
  for (const line of text.split('\n')) {
    if (!line.includes('"tool_use"')) continue;
    let rec; try { rec = JSON.parse(line); } catch { continue; }
    for (const b of (rec.message && Array.isArray(rec.message.content) ? rec.message.content : [])) {
      if (b.type !== 'tool_use' || !/^(Edit|Write|MultiEdit|NotebookEdit)$/.test(b.name)) continue;
      const f = b.input && (b.input.file_path || b.input.notebook_path); if (!f) continue;
      const rel = path.relative(lib.REPO, path.resolve(f));
      if (rel && !rel.startsWith('..') && !path.isAbsolute(rel)) out.add(rel.split(path.sep).join('/'));
    }
  }
  return out;
}

function main() {
  const data = lib.stdinJson();
  const sid = data.session_id;
  if (process.argv.includes('--snapshot')) {
    if (lib.loadState('commit', sid, null)) return;
    lib.saveState('commit', sid, { at: Date.now(), before: Object.fromEntries(changed()) });
    return;
  }
  if (data.stop_hook_active) return;
  const state = lib.loadState('commit', sid, null);   // none: the session began before this hook, trust only its edit tools
  const now = changed();
  const mine = toolEdits(data.transcript_path);
  const left = [...now].filter(([rel, h]) => mine.has(rel) || (state && state.before[rel] !== h)).map(([rel]) => rel).sort();
  if (!left.length) return;
  process.stdout.write(JSON.stringify({
    decision: 'block',
    reason: `Repository rule (CLAUDE.md, "Commits"): this session's changes are not committed: ${left.slice(0, 15).join(', ')}${left.length > 15 ? ` and ${left.length - 15} more` : ''}. `
      + 'Commit them now by explicit path (`git add -- <paths> && git commit -m "<title>"`), title in the style of `git log`: one plain sentence saying what changed for the user. '
      + 'Only if a file is deliberately left (another session is working on it, or you were told not to commit) say which and why in your reply instead.',
  }));
}

try { main(); } catch {}

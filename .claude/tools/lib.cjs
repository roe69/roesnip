'use strict';
// Shared by the hooks (.claude/hooks/): the skills, the paths each one names, per-session state.

const fs = require('fs');
const os = require('os');
const path = require('path');

const REPO = path.resolve(__dirname, '..', '..');
const SKILLS = path.join(REPO, '.claude', 'skills');
const STATE = path.join(os.tmpdir(), 'roesnip-skills');
// Top-level folders a backticked path in a skill may start with.
const TOP = ['src', 'tests', 'helpers', 'tools', 'docs', '.github', '.githooks', '.claude'];
const PATH_RE = new RegExp('^(?:' + TOP.map(t => t.replace('.', '\\.')).join('|') + ')(?:/[\\w.@-]+)*/?$');
const ROOT_FILE_RE = /^[\w.-]+\.(?:json|md|js|yml)$/;

const read = f => { try { return fs.readFileSync(f, 'utf8'); } catch { return ''; } };
const exists = rel => fs.existsSync(path.join(REPO, rel));

/** name, description, disabled from a SKILL.md's front matter. */
function frontmatter(text) {
  const m = text.match(/^---\n([\s\S]*?)\n---/);
  const head = m ? m[1] : '';
  const get = k => { const r = head.match(new RegExp('^' + k + ':[ \\t]*(.*)$', 'm')); return r ? r[1].trim() : ''; };
  return { name: get('name'), description: get('description'), disabled: /^disable-model-invocation:\s*true/m.test(head) };
}
/** Every skill: { name (its folder), file, text, head, lines, mtime }. */
function skills() {
  let names = [];
  try { names = fs.readdirSync(SKILLS).filter(n => !n.startsWith('.')); } catch {}
  const out = [];
  for (const n of names.sort()) {
    const file = path.join(SKILLS, n, 'SKILL.md');
    if (!fs.existsSync(file)) continue;
    const text = read(file);
    out.push({ name: n, file, text, head: frontmatter(text), lines: text.split('\n').length, mtime: fs.statSync(file).mtimeMs });
  }
  return out;
}
/** Backticked tokens of a skill's text that look like repo paths: [{ token, rel, ok }]. */
function pathTokens(text) {
  const out = [], seen = new Set();
  for (const m of text.matchAll(/`([^`\n]+)`/g)) {
    const token = m[1].trim().replace(/:\d+$/, '');
    if (seen.has(token) || /[*<>{} $]/.test(token)) continue;
    if (!PATH_RE.test(token) && !(ROOT_FILE_RE.test(token) && exists(token))) continue;
    seen.add(token);
    out.push({ token, rel: token.replace(/\/$/, ''), ok: exists(token) });
  }
  return out;
}
/** skill name -> the existing repo paths its SKILL.md names (its own folder left out). */
function skillPaths() {
  const map = new Map();
  for (const s of skills()) map.set(s.name, pathTokens(s.text).filter(t => t.ok && !t.rel.startsWith('.claude')).map(t => t.rel));
  return map;
}
/** The skills that name a file or one of its folders, the most specific first: [{ name, depth }]. */
function skillsFor(rel, map = skillPaths()) {
  rel = String(rel).replace(/\\/g, '/').replace(/^\.\//, '');
  const hits = [];
  for (const [name, paths] of map) {
    let best = 0;
    for (const p of paths) if (rel === p || rel.startsWith(p + '/')) best = Math.max(best, p.split('/').length);
    if (best) hits.push({ name, depth: best });
  }
  return hits.sort((a, b) => b.depth - a.depth || a.name.localeCompare(b.name));
}

// ---- per-session state (which skills were named already, which commits were looked at)
const stateFile = (kind, sid) => path.join(STATE, kind + '-' + String(sid || 'none').replace(/\W/g, '_') + '.json');
function loadState(kind, sid, fallback) { try { return JSON.parse(fs.readFileSync(stateFile(kind, sid), 'utf8')); } catch { return fallback; } }
function saveState(kind, sid, value) { try { fs.mkdirSync(STATE, { recursive: true }); fs.writeFileSync(stateFile(kind, sid), JSON.stringify(value)); } catch {} }

/** Print a hook's note for the model. */
function hookNote(event, text) { if (text) process.stdout.write(JSON.stringify({ hookSpecificOutput: { hookEventName: event, additionalContext: text } })); }
function stdinJson() { try { return JSON.parse(fs.readFileSync(0, 'utf8')); } catch { return {}; } }

module.exports = { REPO, skills, pathTokens, skillPaths, skillsFor, loadState, saveState, hookNote, stdinJson };

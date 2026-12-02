import { api, ago, h, haptic, tp, tpv, WIDGET_ICONS } from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

// ---------------------------------------------------------------- Work tracks: recent work across GitHub repositories
// The agent asks GitHub (through the gh CLI on the computer) every 3 minutes and keeps the answer; the widget reads it
// from /api/work/tracks and groups the repositories into this widget's own sections ("DFC: owner/a, owner/b"), with the
// active repositories in none of them under Other. Everything is shown with textContent (h), so names, commit subjects and
// HANDOFF.md lines stay literal text. Tap a branch to show or hide its HANDOFF.md lines.

const DAY = 86_400_000;
const REPO = /^[A-Za-z0-9-]+\/[A-Za-z0-9._-]+$/;
let styled = false;

function addStyle() {
  if (styled) return;
  styled = true;
  const css = document.createElement('style');
  css.textContent = `
.w-worktracks { padding: 9px 12px; display: flex; flex-direction: column; gap: 6px; overflow: hidden; }
.wt-section { display: flex; align-items: baseline; gap: 6px; margin-top: 8px; padding: 0 6px; font-size: 13px; font-weight: 800;
  letter-spacing: .04em; color: var(--c, #c9d1d9); }
.wt-section:first-child { margin-top: 0; }
.wt-section .wt-n, .wt-repo .wt-n { margin-left: auto; font-weight: 600; letter-spacing: 0; color: var(--muted); }
.wt-repo { display: flex; align-items: baseline; gap: 6px; margin-top: 2px; padding: 0 6px; font-size: 12px; font-weight: 700; color: var(--muted); min-width: 0; }
.wt-repo .wt-rn { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.wt-row { padding: 3px 6px 3px 14px; border-radius: 8px; font-size: 13px; cursor: pointer; }
.wt-row.stale { opacity: .45; }
.wt-l1 { display: flex; align-items: baseline; gap: 6px; min-width: 0; }
.wt-name { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.wt-task { flex: none; font-size: 10px; font-weight: 700; padding: 1px 5px; border-radius: 6px; background: rgba(148,163,184,.18); }
.wt-time { flex: none; margin-left: auto; color: var(--muted); font-size: 11px; white-space: nowrap; }
.wt-l2 { display: flex; gap: 6px; color: var(--muted); font-size: 12px; min-width: 0; }
.wt-ab { flex: none; font-variant-numeric: tabular-nums; }
.wt-subj { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.wt-handoff { margin: 4px 0 2px; padding: 4px 6px; border-left: 2px solid rgba(148,163,184,.4); font-size: 11px; line-height: 1.35;
  color: var(--muted); white-space: pre-wrap; overflow-wrap: anywhere; }
.wt-empty { padding: 1px 6px 1px 14px; color: var(--muted); font-size: 12px; }`;
  document.head.append(css);
}

/** This widget's sections: [{ name, repos }], and the lines it could not use. */
export function parseSections(raw) {
  const lines = Array.isArray(raw) ? raw : typeof raw === 'string' ? raw.split('\n') : [];
  const sections = [], errors = [], seen = new Set();
  for (const line of lines.map((l) => String(l ?? '').trim())) {
    if (!line || line.startsWith('#')) continue;
    const colon = line.indexOf(':');
    const name = colon > 0 ? line.slice(0, colon).trim() : '';
    if (!name) { errors.push(line + ': ' + tp("write it as 'Section name: owner/repo, owner/repo'")); continue; }
    const tokens = line.slice(colon + 1).split(/[\s,]+/).filter(Boolean);
    const repos = [];
    for (const t of tokens) {
      if (!REPO.test(t)) continue;
      const key = t.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
      repos.push(t);
    }
    sections.push({ name, repos });
  }
  return { sections, errors };
}

W.worktracks = {
  needs: ['tick'],
  create(box, { o }) {
    addStyle();
    // set here, not when the module loads: main.js imports this module before its own WIDGET_ICONS exists
    if (WIDGET_ICONS && !WIDGET_ICONS.worktracks) WIDGET_ICONS.worktracks = '🧵';
    const { sections } = parseSections(o.sections);
    const days = Math.min(90, Math.max(1, +o.days || 30));
    const dimMs = Math.max(1, +o.dimHours || 24) * 3_600_000;
    const showOther = o.other !== false;
    let data = null, failed = false, fetchedAt = 0, lastKey = '';
    const open = new Set(); // "repo branch" keys whose HANDOFF.md lines are shown
    const load = () => api('/work/tracks', 'GET', 5000).then((r) => { data = r; failed = false; fetchedAt = Date.now(); }, () => { failed = true; return false; });
    // the agent's clock: its "now" when it answered plus the time since (the phone's own clock may be off)
    const agentNow = () => (data ? data.now + (Date.now() - fetchedAt) : Date.now());
    const when = (ms) => ago(Date.now() - (agentNow() - ms));

    const render = () => {
      // the times are in minutes: draw again when the minute changes or something is opened, not on every tick
      const key = JSON.stringify([data, failed, Math.floor(agentNow() / 60000), [...open]]);
      if (key === lastKey) return;
      lastKey = key;
      const title = h('div', 'w-title', tp('Work tracks'));
      if (!data) { box.replaceChildren(h('div', 'empty', failed ? tp('Agent not reachable') : tp('Loading…'))); return; }
      if (!data.enabled) { box.replaceChildren(title, h('div', 'empty', tp('Name your sections in this widget’s settings'))); return; }
      const s = data.snapshot;
      const configErrors = (data.configErrors || []).map((e) => h('div', 'st-error', e));
      if (!s) { box.replaceChildren(title, ...configErrors, h('div', 'empty', tp('Asking GitHub…'))); return; }
      const now = agentNow(), since = now - days * DAY;
      const byName = new Map((s.repos || []).map((r) => [r.repo.toLowerCase(), r]));
      const short = (full) => (s.viewer && full.toLowerCase().startsWith(s.viewer.toLowerCase() + '/') ? full.slice(full.indexOf('/') + 1) : full);
      const recent = (r) => (r ? r.branches.filter((b) => b.lastCommitAt >= since) : []);
      let active = 0, total = 0;

      const repoBlock = (full) => {
        const r = byName.get(full.toLowerCase());
        const branches = recent(r);
        total += branches.length;
        active += branches.filter((b) => now - b.lastCommitAt <= dimMs).length;
        const pushed = r && r.pushedAt ? r.pushedAt : null;
        const out = [h('div', 'wt-repo', h('span', 'wt-rn', short(r ? r.repo : full)),
          h('span', 'wt-n', pushed ? tpv('pushed {when}', { when: when(pushed) }) : ''))];
        if (r && r.error) out.push(h('div', 'st-error', r.error));
        else if (!r) out.push(h('div', 'wt-empty', tp('Waiting for GitHub…')));
        else if (!branches.length && !(pushed && pushed >= since)) out.push(h('div', 'wt-empty', tpv('No updates in {days} days', { days })));
        for (const b of branches) out.push(branchRow(r, b, now));
        if (r && r.hidden > 0) out.push(h('div', 'wt-empty', tpv('+{n} more branches', { n: r.hidden })));
        if (r && r.more) out.push(h('div', 'wt-empty', tp('Only the first 100 branches were checked')));
        return out;
      };

      const list = [];
      const inSection = new Set();
      for (const sec of sections) {
        sec.repos.forEach((r) => inSection.add(r.toLowerCase()));
        const blocks = sec.repos.flatMap(repoBlock);
        const n = sec.repos.reduce((k, r) => k + recent(byName.get(r.toLowerCase())).length, 0);
        list.push(h('div', 'wt-section', h('span', null, sec.name), h('span', 'wt-n', String(n))), ...blocks);
        if (!sec.repos.length) list.push(h('div', 'wt-empty', tp('No repositories in this section')));
      }
      if (showOther) {
        const others = (s.repos || []).filter((r) => !inSection.has(r.repo.toLowerCase())
          && (recent(r).length || (r.pushedAt && r.pushedAt >= since)));
        if (others.length) {
          const n = others.reduce((k, r) => k + recent(r).length, 0);
          list.push(h('div', 'wt-section', h('span', null, sections.length ? tp('Other') : tp('Repositories')), h('span', 'wt-n', String(n))),
            ...others.flatMap((r) => repoBlock(r.repo)));
        }
      }
      if (!list.length) list.push(h('div', 'empty', tpv('No updates in {days} days', { days })));
      box.replaceChildren(...[
        h('div', 'st-head', title, h('span', 'st-count', tpv('{active} active · {total} in {days} days', { active, total, days }))),
        ...configErrors,
        s.error ? h('div', 'st-error', 'GitHub: ' + s.error + (s.updatedAt ? ' · ' + when(s.updatedAt) : '')) : null,
        failed ? h('div', 'st-error', tp('Agent not reachable: showing the last list')) : null,
        ...(s.notes || []).map((n) => h('div', 'st-error', n)),
        h('div', 'st-list', ...list),
      ].filter(Boolean));
    };

    const branchRow = (r, b, now) => {
      const id = r.repo + ' ' + b.name;
      const ab = b.ahead == null ? '' : `↑${b.ahead} ↓${b.behind}`;
      const row = h('div', 'wt-row' + (now - b.lastCommitAt > dimMs ? ' stale' : ''),
        h('div', 'wt-l1', h('span', 'wt-name', b.name), ...b.tasks.map((t) => h('span', 'wt-task', t)), h('span', 'wt-time', when(b.lastCommitAt))),
        h('div', 'wt-l2', ab ? h('span', 'wt-ab', ab) : null, h('span', 'wt-subj', b.subject)),
        open.has(id) ? h('div', 'wt-handoff', b.handoff ? b.handoff.join('\n') : tp('No HANDOFF.md on this branch')) : null);
      row.addEventListener('click', () => {
        haptic();
        if (open.has(id)) open.delete(id); else open.add(id);
        render();
      });
      return row;
    };

    const tick = every(30_000, async () => { const ok = await load(); render(); return ok; }, 15_000);
    return { update: () => { tick(); render(); } };
  },
};

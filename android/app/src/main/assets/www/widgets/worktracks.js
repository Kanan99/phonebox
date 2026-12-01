import { api, ago, h, haptic, tp, tpv, WIDGET_ICONS } from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

// ---------------------------------------------------------------- Work tracks: branches pushed in the last 7 days
// The agent asks GitHub (through the gh CLI on the computer) every 3 minutes and keeps the answer; the widget reads it
// from /api/work/tracks. Everything is shown with textContent (h), so branch names, commit subjects and HANDOFF.md lines
// stay literal text. Tap a branch to show or hide its HANDOFF.md lines.

const STALE_MS = 24 * 3600_000;
let styled = false;

function addStyle() {
  if (styled) return;
  styled = true;
  const css = document.createElement('style');
  css.textContent = `
.w-worktracks { padding: 9px 12px; display: flex; flex-direction: column; gap: 6px; overflow: hidden; }
.wt-group { display: flex; align-items: baseline; gap: 6px; margin-top: 6px; padding: 0 6px; font-size: 11px; font-weight: 700;
  letter-spacing: .06em; text-transform: uppercase; color: var(--muted); }
.wt-group:first-child { margin-top: 0; }
.wt-group .wt-n { margin-left: auto; font-weight: 600; letter-spacing: 0; }
.wt-row { padding: 4px 6px; border-radius: 8px; font-size: 13px; cursor: pointer; }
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
.wt-empty { padding: 2px 6px; color: var(--muted); font-size: 12px; }`;
  document.head.append(css);
}

W.worktracks = {
  needs: ['tick'],
  create(box) {
    addStyle();
    // set here, not when the module loads: main.js imports this module before its own WIDGET_ICONS exists
    if (WIDGET_ICONS && !WIDGET_ICONS.worktracks) WIDGET_ICONS.worktracks = '🧵';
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
      if (!data.enabled) { box.replaceChildren(title, h('div', 'empty', tp('Add repositories in this widget’s settings'))); return; }
      const s = data.snapshot;
      const configErrors = (data.configErrors || []).map((e) => h('div', 'st-error', e));
      if (!s) { box.replaceChildren(title, ...configErrors, h('div', 'empty', tp('Asking GitHub…'))); return; }
      const now = agentNow();
      const repos = s.repos || [];
      const active = repos.reduce((n, r) => n + r.branches.filter((b) => now - b.lastCommitAt <= STALE_MS).length, 0);
      const total = repos.reduce((n, r) => n + r.branches.length, 0);
      const list = [];
      for (const r of repos) {
        const head = (r.project != null ? r.project + ' · ' : '') + r.label;
        list.push(h('div', 'wt-group', h('span', null, head), h('span', 'wt-n', r.branches.length + (r.more ? '+' : ''))));
        if (r.error) list.push(h('div', 'st-error', r.repo + ': ' + r.error));
        if (!r.branches.length && !r.error) list.push(h('div', 'wt-empty', tp('No branches pushed in 7 days')));
        for (const b of r.branches) list.push(branchRow(r, b, now));
      }
      if (!repos.length && !configErrors.length) list.push(h('div', 'empty', tp('Add repositories in this widget’s settings')));
      box.replaceChildren(...[
        h('div', 'st-head', title, h('span', 'st-count', tpv('{active} active · {total} in 7 days', { active, total }))),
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
      const row = h('div', 'wt-row' + (now - b.lastCommitAt > STALE_MS ? ' stale' : ''),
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

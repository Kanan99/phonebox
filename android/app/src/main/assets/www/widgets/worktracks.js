import { api, bridge, h, haptic, icon, lastUserTouch, PREVIEW, tp, tpv, WIDGET_ICONS } from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

// ---------------------------------------------------------------- Work tracks: which work tracks are waiting on me
// The agent asks GitHub (through the gh CLI on the computer) every 3 minutes and keeps the answer; the widget reads it
// from /api/work/tracks and lays it out as a board: one column per section ("DFC: owner/a, owner/b"), the active
// repositories in no section under Other. A session marks its branch with a status line on line 1 of HANDOFF.md
// (docs/WORK_TRACKS.md); blocked tracks come first, are never dimmed, and are counted in "need you". A row opens its
// details (HANDOFF lines, ahead/behind, tasks, pull request); a column header opens the whole column. A branch's pull
// request shows as "#123 ✓" (the glyph is its CI, as in the GitHub widget; the review as a word); a tap on it opens it. Everything is drawn with
// textContent (h): names, subjects, waiting text and HANDOFF lines stay literal text.

const DAY = 86_400_000;
const REPO = /^[A-Za-z0-9-]+\/[A-Za-z0-9._-]+$/;
const ROW_H = 46;          // two lines, at least the 44 px a finger needs
const IDLE_CLOSE = 5 * 60_000;
const ORDER = { blocked: 0, review: 1, working: 2, done: 4 };
// a state is shown as written, but only these become a class name (data never goes into className)
const rank = (state) => (Object.prototype.hasOwnProperty.call(ORDER, state) ? ORDER[state] : 3);
const stateClass = (state) => (Object.prototype.hasOwnProperty.call(ORDER, state) ? state : 'other');
// the id of a session address the agent sent; checked again here, and the app builds the address itself from it
const SESSION = /^https:\/\/claude\.ai\/code\/session_([A-Za-z0-9]{1,64})$/;
// pull request: the CI glyph of the tip commit (prRow's set) and the review as a word; only these become text or a class
const CI_GLYPH = { SUCCESS: '✓', FAILURE: '✗', ERROR: '✗', PENDING: '●', EXPECTED: '●' };
const REVIEW = { APPROVED: ['approved', 'approved'], CHANGES_REQUESTED: ['changes', 'changes'], REVIEW_REQUIRED: [null, 'review required'] };
const own = (map, key) => (Object.prototype.hasOwnProperty.call(map, key) ? map[key] : null);
let styled = false;

function addStyle() {
  if (styled) return;
  styled = true;
  const css = document.createElement('style');
  css.textContent = `
.w-worktracks { padding: 9px 12px; display: flex; flex-direction: column; gap: 6px; overflow: hidden; }
.wt-top { display: flex; align-items: center; gap: 8px; min-width: 0; }
.wt-top .st-count { margin-left: auto; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.wt-need { color: #fca5a5; font-weight: 800; }
.wt-bang { flex: none; min-width: 28px; min-height: 28px; border: 0; border-radius: 8px; background: rgba(245,158,11,.18); color: #fcd34d; font-weight: 800; font-size: 14px; cursor: pointer; }
.wt-board { flex: 1; min-height: 0; display: grid; gap: 10px; }
.wt-col { min-width: 0; min-height: 0; display: flex; flex-direction: column; overflow: hidden; }
.wt-colhead { display: flex; align-items: baseline; gap: 6px; min-height: 28px; padding: 2px 4px; border: 0; border-bottom: 1px solid var(--line);
  background: transparent; color: var(--text); font: inherit; text-align: left; cursor: pointer; }
.wt-colhead b { font-size: 14px; letter-spacing: .03em; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.wt-colhead .wt-n { margin-left: auto; color: var(--muted); font-size: 12px; white-space: nowrap; }
.wt-row { min-height: ${ROW_H}px; padding: 4px 4px; border-radius: 8px; cursor: pointer; display: flex; flex-direction: column; justify-content: center; min-width: 0; }
.wt-row.blocked { background: rgba(239,68,68,.10); box-shadow: inset 2px 0 0 #ef4444; }
.wt-row.stale { opacity: .5; }
.wt-l1 { display: flex; align-items: baseline; gap: 5px; min-width: 0; }
.wt-name { font-size: 14px; font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
.wt-age { flex: none; margin-left: auto; color: var(--muted); font-size: 12px; white-space: nowrap; }
.wt-l2 { color: var(--muted); font-size: 12px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.wt-row.blocked .wt-l2 { color: #fecaca; }
.wt-chip { flex: none; font-size: 11px; font-weight: 700; padding: 1px 5px; border-radius: 6px; background: rgba(148,163,184,.18); color: #cbd5e1; }
.wt-chip.blocked { background: rgba(239,68,68,.18); color: #fca5a5; }
.wt-chip.review { background: rgba(96,165,250,.18); color: #93c5fd; }
.wt-chip.working { background: rgba(245,158,11,.18); color: #fcd34d; }
.wt-chip.done, .wt-chip.unsure, .wt-chip.other { background: rgba(156,163,175,.16); color: #9ca3af; }
.wt-chip.wt-pr { background: rgba(148,163,184,.12); color: #e2e8f0; font-weight: 600; }
.wt-chip.wt-pr.approved { color: #86efac; }
.wt-chip.wt-pr.changes { color: #fca5a5; }
.wt-chip.wt-pr.draft, .wt-chip.wt-pr.closed { opacity: .65; }
.wt-chip.wt-pr.link { cursor: pointer; }
.wt-more, .wt-quiet { padding: 2px 4px; color: var(--muted); font-size: 12px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.wt-more { cursor: pointer; }
.wt-sum { display: flex; flex-direction: column; gap: 2px; min-height: 0; overflow: hidden; }
.wt-sumrow { display: flex; align-items: baseline; gap: 8px; min-height: 36px; padding: 4px; border-bottom: 1px solid var(--line); cursor: pointer; }
.wt-sumrow b { font-size: 14px; }
.wt-sumrow .wt-n { margin-left: auto; color: var(--muted); font-size: 12px; white-space: nowrap; }
.wt-empty { padding: 4px; color: var(--muted); font-size: 12px; }
.wt-panel { width: min(640px, 100%); }
.wt-panel .wt-nav { display: flex; align-items: center; gap: 4px; }
.wt-panel .wt-nav button { min-width: 40px; min-height: 36px; border: 0; border-radius: 8px; background: rgba(148,163,184,.14); color: var(--text); font-size: 16px; cursor: pointer; }
.wt-panel .wt-wait { margin: 12px 0 0; padding: 8px 10px; border-radius: 10px; background: rgba(239,68,68,.12); color: #fecaca; font-size: 13px; overflow-wrap: anywhere; }
.wt-panel .wt-subject { margin: 12px 0 0; font-size: 13px; overflow-wrap: anywhere; }
.wt-panel .wt-handoff { margin: 12px 0 0; padding: 8px 10px; border-left: 2px solid rgba(148,163,184,.4); color: var(--muted); font-size: 12px;
  line-height: 1.45; white-space: pre-wrap; overflow-wrap: anywhere; }
.wt-panel .wt-open { display: inline-flex; align-items: center; gap: 8px; min-height: 44px; margin: 12px 0 0; padding: 0 16px;
  border: 1px solid var(--accent, #2dd4bf); border-radius: 10px; background: rgba(148,163,184,.14); color: var(--text); font: inherit;
  font-size: 14px; font-weight: 700; cursor: pointer; }
.wt-panel .wt-errors div { padding: 6px 0; border-top: 1px solid var(--line); color: #fcd34d; font-size: 12px; overflow-wrap: anywhere; }`;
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
    const repos = [];
    for (const t of line.slice(colon + 1).split(/[\s,]+/).filter(Boolean)) {
      if (!REPO.test(t) || seen.has(t.toLowerCase())) continue;
      seen.add(t.toLowerCase());
      repos.push(t);
    }
    sections.push({ name, repos });
  }
  return { sections, errors };
}

/** Compact age: "42m", "5h", "3d". */
const shortAge = (ms) => (ms < 3_600_000 ? Math.max(1, Math.round(ms / 60_000)) + 'm' : ms < DAY ? Math.round(ms / 3_600_000) + 'h' : Math.round(ms / DAY) + 'd');

W.worktracks = {
  needs: ['tick'],
  create(box, { o, page, w }) {
    addStyle();
    // set here, not when the module loads: main.js imports this module before its own WIDGET_ICONS exists
    if (WIDGET_ICONS && !WIDGET_ICONS.worktracks) WIDGET_ICONS.worktracks = '🧵';
    // the phone's own reading of the lines: the preview, and an agent without ?widget= (or before its first answer)
    const ownSections = parseSections(o.sections).sections;
    // not in the settings preview: there the lines being edited are not saved yet, so the agent's reading would be stale
    const path = '/work/tracks' + (!PREVIEW && page && w ? '?widget=' + encodeURIComponent(`${page.id}/${w.id}`) : '');
    const days = Math.min(90, Math.max(1, +o.days || 30));
    const dimMs = Math.max(1, +o.dimHours || 24) * 3_600_000;
    const only = String(o.only || '').split(',').map((x) => x.trim().toLowerCase()).filter(Boolean);
    // Other (otherRepos): "on" always, "off" never, "auto" (the default) only while this widget lists no repository or
    // "only" names Other. Saved before otherRepos existed: the old "other": false means never (true was just the default)
    const otherMode = typeof o.otherRepos === 'string' ? o.otherRepos : o.other === false ? 'off' : 'auto';
    const showOther = otherMode === 'on' || (otherMode !== 'off' && (!ownSections.some((s) => s.repos.length) || only.includes('other')));
    const showClosed = o.showClosed === true;
    // this widget's task id prefixes (the agent finds the ids for every widget's prefixes together; each shows its own).
    // The agent's reading of the option when it sends one (data.widget.taskPrefixes); else the same rules here (the
    // preview, an older agent): without the option the defaults, an empty text none, commas or white space between, list
    // entries trimmed, only 1 to 6 capital letters (the agent reports the rest), each once, at most 20
    const PREFIX = /^[A-Z]{1,6}$/;
    const ownPrefixes = [...new Set((o.taskPrefixes == null ? ['RL', 'DEP', 'D', 'X']
      : Array.isArray(o.taskPrefixes) ? o.taskPrefixes.map((p) => (typeof p === 'string' ? p.trim() : ''))
        : String(o.taskPrefixes).split(/[\s,\uFEFF]+/)).filter((p) => PREFIX.test(p)))].slice(0, 20);
    const prefixes = () => new Set(data && data.widget && Array.isArray(data.widget.taskPrefixes)
      ? data.widget.taskPrefixes.filter((p) => typeof p === 'string' && PREFIX.test(p)) : ownPrefixes);
    const tasksOf = (b) => {
      const allowed = prefixes();
      return (Array.isArray(b.tasks) ? b.tasks : []).filter((id) => typeof id === 'string' && allowed.has(id.slice(0, id.lastIndexOf('-'))));
    };
    const layout = ['board', 'summary'].includes(o.layout) ? o.layout : 'auto';
    let data = null, failed = false, fetchedAt = 0, lastKey = '';
    let dialog = null; // { backdrop, dismiss, refresh } of the open details panel
    const load = () => api(path, 'GET', 5000).then((r) => { data = r; failed = false; fetchedAt = Date.now(); }, () => { failed = true; return false; });
    // the agent's clock: its "now" when it answered plus the time since (the phone's own clock may be off)
    const agentNow = () => (data ? data.now + (Date.now() - fetchedAt) : Date.now());

    // ---------------------------------------------------------------- the model (null while there is no list)
    const model = () => {
      if (!data || !data.enabled || !data.snapshot) return null;
      const s = data.snapshot, now = agentNow(), since = now - days * DAY;
      // the agent's reading of this widget's lines (the same rules as the list it polls), else the phone's own
      // (its names cut at 24 characters: the phone's own full names are kept, line for line, when both read the same lines)
      const agentSections = data.widget && Array.isArray(data.widget.sections) ? data.widget.sections.filter((x) => x && typeof x.name === 'string'
        && Array.isArray(x.repos)).map((x) => ({ name: x.name, repos: x.repos.filter((r) => typeof r === 'string' && REPO.test(r)) })) : null;
      const sections = !agentSections ? ownSections : agentSections.map((x, i) =>
        (agentSections.length === ownSections.length ? { name: ownSections[i].name, repos: x.repos } : x));
      const byName = new Map((s.repos || []).map((r) => [r.repo.toLowerCase(), r]));
      const short = (full) => (s.viewer && full.toLowerCase().startsWith(s.viewer.toLowerCase() + '/') ? full.slice(full.indexOf('/') + 1) : full);
      const track = (r, b) => {
        const state = b.status ? b.status.state : null;
        const workAt = b.workAt || b.lastCommitAt;
        // "working" with a status older than the dim threshold may be stale: shown as "working?"
        const unsure = state === 'working' && now - (b.status.at || workAt) > dimMs;
        const blocked = state === 'blocked';
        // a blocked track is timed from when it said so (its status line, else its last commit): how long it has waited
        const waited = blocked ? Math.max(0, now - (b.status.at || b.lastCommitAt)) : null;
        return { r, b, repo: short(r.repo), state, unsure, blocked, workAt, age: Math.max(0, now - workAt), waited };
      };
      // a branch is in the window by its last commit (a status update keeps a blocked branch in it)
      const tracksOf = (r) => (r ? r.branches.filter((b) => b.lastCommitAt >= since).map((b) => track(r, b)) : []);
      const sort = (list) => list.sort(compare);
      const errors = [...(data.configErrors || [])];
      const notes = (r) => {
        if (r.error) errors.push(short(r.repo) + ': ' + r.error);
        if (r.more) errors.push(short(r.repo) + ': ' + tpv('only the first {n} branches were checked', { n: r.checked > 0 ? r.checked : 100 }));
      };
      // one column per section, then Other; keyed by position, so two sections with one name stay apart
      const column = (id, name, repos, other) => {
        repos.forEach(({ r }) => r && notes(r));
        const tracks = sort(repos.flatMap(({ r }) => (r && !r.error ? tracksOf(r) : [])));
        const quiet = repos.filter(({ r }) => r && !r.error && !tracksOf(r).length && !r.hidden)
          .map(({ name: n, r }) => short(n) + (r.pushedAt ? ' ' + shortAge(Math.max(0, now - r.pushedAt)) : ''));
        const waiting = repos.filter(({ r }) => !r).map(({ name: n }) => short(n));
        const notRead = repos.reduce((k, { r }) => k + (r && r.hidden ? r.hidden : 0), 0);
        return { id, name, other, tracks, quiet, waiting, notRead, empty: !repos.length };
      };
      const cols = sections.map((sec, i) => column('s' + i, sec.name,
        sec.repos.map((n) => ({ name: n, r: byName.get(n.toLowerCase()) })), false));
      if (showOther) {
        const inSection = new Set(sections.flatMap((sec) => sec.repos.map((r) => r.toLowerCase())));
        const others = (s.repos || []).filter((r) => !inSection.has(r.repo.toLowerCase()) && !r.error
          && (tracksOf(r).length || (r.pushedAt && r.pushedAt >= since) || r.hidden));
        if (others.length) cols.push(column('other', sections.length ? tp('Other') : tp('Repositories'), others.map((r) => ({ name: r.repo, r })), true));
      }
      const shown = only.length ? cols.filter((c) => only.includes(c.other ? 'other' : c.name.toLowerCase())) : cols;
      if (s.error) errors.push('GitHub: ' + s.error + (s.updatedAt ? ' · ' + tpv('list {age} old', { age: shortAge(Math.max(0, now - s.updatedAt)) }) : ''));
      if (failed) errors.push(tp('Agent not reachable: showing the last list'));
      errors.push(...(s.notes || []));
      const all = shown.flatMap((c) => c.tracks);
      return {
        now, cols: shown, errors,
        need: all.filter((t) => t.blocked).length,
        active: all.filter((t) => !t.blocked && t.state !== 'done' && t.age <= dimMs).length,
        total: all.length,
      };
    };
    // blocked first (the longest wait first: the most overdue), then review, working, other states, done; then the newest work
    const compare = (a, b) => rank(a.state) - rank(b.state) || (a.blocked && b.blocked ? b.waited - a.waited : 0) || a.age - b.age;

    // ---------------------------------------------------------------- pieces
    const chip = (t) => (t.state ? h('span', 'wt-chip ' + (t.unsure ? 'unsure' : stateClass(t.state)), t.unsure ? 'working?' : t.state) : null);
    // the branch's pull request, unless it is merged or closed and the widget hides those (the default)
    const prOf = (t) => {
      const p = t.b.pr;
      if (!p || !(p.number > 0) || !REPO.test(p.repo || '')) return null;
      return p.state === 'OPEN' || showClosed ? p : null;
    };
    // opens it on the phone: only in the app (not the settings preview); the app builds the address from repo and number
    const canOpenPr = () => !!(bridge && bridge.openGitHubPullRequest && !PREVIEW);
    const openPr = (p) => { haptic(); bridge.openGitHubPullRequest(p.repo, p.number); };
    const prChip = (p, wide) => {
      const review = own(REVIEW, p.review), glyph = own(CI_GLYPH, p.ci);
      const word = wide && review ? review[0] : null;
      const text = '#' + p.number + (glyph ? ' ' + glyph : '') + (word ? ' ' + word : '');
      const x = h('span', 'wt-chip wt-pr' + (review && review[0] ? ' ' + review[0] : '')
        + (p.draft ? ' draft' : '') + (p.state !== 'OPEN' ? ' closed' : ''), text);
      if (canOpenPr()) {
        x.classList.add('link');
        // the row's own tap opens the details: the chip's tap is the pull request's alone
        x.addEventListener('click', (e) => { e.stopPropagation(); openPr(p); });
      }
      return x;
    };
    const prText = (p) => ['#' + p.number, p.state.toLowerCase(), p.draft ? 'draft' : null,
      own(CI_GLYPH, p.ci) ? 'CI ' + own(CI_GLYPH, p.ci) : null, own(REVIEW, p.review) ? own(REVIEW, p.review)[1] : null].filter(Boolean).join(' · ');
    const rowEl = (t, onOpen, chips = 2) => {
      const l2 = t.repo + ' · ' + (t.blocked ? (t.b.status.waiting || tp('waiting on you')) : t.b.subject);
      // in a narrow column the red "blocked" chip already says what the age means
      const age = t.blocked && chips > 0 ? tpv('waiting {age}', { age: shortAge(t.waited) }) : shortAge(t.blocked ? t.waited : t.age);
      // the pull request takes the first chip place, task ids the rest
      const pr = chips > 0 ? prOf(t) : null;
      const row = h('div', 'wt-row' + (t.blocked ? ' blocked' : '') + (!t.blocked && t.age > dimMs ? ' stale' : ''),
        h('div', 'wt-l1', chip(t), pr ? prChip(pr, chips >= 2) : null, ...tasksOf(t.b).slice(0, chips - (pr ? 1 : 0)).map((x) => h('span', 'wt-chip', x)),
          h('span', 'wt-name', t.b.name.replace(/^(feat|fix|feature|bugfix|chore)\//, '')), h('span', 'wt-age', age)),
        h('div', 'wt-l2', l2));
      row.tabIndex = 0;
      row.setAttribute('role', 'button');
      row.addEventListener('click', () => { haptic(); onOpen(); });
      row.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onOpen(); } });
      return row;
    };
    const keyOf = (t) => t.r.repo + ' ' + t.b.name;

    // ---------------------------------------------------------------- details panel (the Sessions widget's dialog look)
    const openPanel = (build) => {
      // one panel at a time, also one left open by this widget before the layout was rebuilt (a rotation)
      document.querySelectorAll('.wt-backdrop').forEach((b) => b.click());
      const backdrop = h('div', 'session-backdrop wt-backdrop');
      const panel = h('div', 'session-panel wt-panel');
      panel.setAttribute('role', 'dialog');
      panel.setAttribute('aria-modal', 'true');
      const onKey = (e) => { if (e.key === 'Escape') dismiss(); };
      const opened = Date.now();
      const idle = setInterval(() => { if (Date.now() - Math.max(opened, lastUserTouch) > IDLE_CLOSE) dismiss(); }, 30_000);
      // Back and Escape reach this through main.js closeSessionDetails(), which clicks the backdrop
      const dismiss = () => { clearInterval(idle); backdrop.remove(); document.removeEventListener('keydown', onKey); if (dialog && dialog.backdrop === backdrop) dialog = null; };
      backdrop.addEventListener('click', (e) => { if (e.target === backdrop) dismiss(); });
      document.addEventListener('keydown', onKey);
      const close = h('button', 'session-close', icon('x'));
      close.setAttribute('aria-label', tp('Close'));
      close.addEventListener('click', dismiss);
      const fill = () => {
        const m = model();
        const top = panel.scrollTop;
        panel.replaceChildren(...(m ? build(m, close) : [h('div', 'session-panel-head', h('span', null, tp('Work tracks')), close), h('p', 'wt-subject', tp('Asking GitHub…'))]));
        panel.scrollTop = top;
      };
      backdrop.append(panel);
      document.body.append(backdrop);
      dialog = { backdrop, dismiss, refresh: fill };
      fill();
    };
    // the cloud session behind the track's last commit: only in the phone app (not the settings preview), and only
    // through the app's own method, which opens nothing but a claude.ai session
    const openSession = (b) => {
      const id = b.sessionUrl && SESSION.exec(b.sessionUrl);
      if (!id || PREVIEW || !bridge || !bridge.openClaudeSession) return null;
      const button = h('button', 'wt-open', icon('external-link'), tp('Open session'));
      button.addEventListener('click', () => { haptic(); bridge.openClaudeSession(id[1]); });
      return button;
    };
    const prButton = (p) => {
      if (!p || !canOpenPr()) return null;
      const button = h('button', 'wt-open', icon('external-link'), tp('Open pull request'));
      button.addEventListener('click', () => openPr(p));
      return button;
    };
    const cell = (label, value) => (value == null || value === '' ? null : h('div', 'session-cell', h('span', null, tp(label)), h('strong', null, String(value))));
    const navButton = (text, label, fn) => { const x = h('button', null, text); x.setAttribute('aria-label', tp(label)); x.addEventListener('click', fn); return x; };

    const openTrack = (colId, key) => openPanel((m, close) => {
      const col = m.cols.find((c) => c.id === colId);
      const list = col ? col.tracks : [];
      const i = list.findIndex((t) => keyOf(t) === key);
      const back = h('button', 'session-close', '‹ ' + (col ? col.name : tp('Work tracks')));
      back.addEventListener('click', () => openColumn(colId));
      if (i < 0) return [h('div', 'session-panel-head', back, close), h('p', 'wt-subject', tp('This branch is no longer in the list'))];
      const t = list[i], b = t.b, st = b.status, pr = prOf(t);
      const step = (d) => openTrack(colId, keyOf(list[(i + d + list.length) % list.length]));
      const nav = list.length > 1 ? h('span', 'wt-nav', navButton('‹', 'Previous', () => step(-1)), h('span', null, `${i + 1}/${list.length}`), navButton('›', 'Next', () => step(1))) : null;
      const ago = (ms) => shortAge(Math.max(0, m.now - ms)) + ' ' + tp('ago');
      return [
        h('div', 'session-panel-head', back, nav, close),
        h('h2', null, b.name),
        h('div', 'session-grid',
          cell('Repository', t.repo),
          cell('State', st ? (t.unsure ? 'working?' : st.state) + (st.decisions != null ? ' · ' + tpv('{n} decisions', { n: st.decisions }) : '') : null),
          t.blocked ? cell('Waiting for', shortAge(t.waited)) : cell('Status written', st && st.at ? ago(st.at) : null),
          cell('Last work', ago(t.workAt)),
          cell('Ahead / behind', b.ahead == null ? null : `↑${b.ahead} ↓${b.behind}`),
          cell('Tasks', tasksOf(b).join(' ') || null),
          cell('Pull request', pr ? prText(pr) : null),
          cell('Last commit', b.lastCommitAt !== t.workAt ? ago(b.lastCommitAt) : null)),
        st && st.waiting ? h('p', 'wt-wait', tp('Needs from you') + ': ' + st.waiting) : null,
        openSession(b),
        prButton(pr),
        h('p', 'wt-subject', b.subject),
        h('div', 'wt-handoff', b.handoff == null ? tp('No HANDOFF.md on this branch (or its lines are turned off)')
          : b.handoff.length ? b.handoff.join('\n') : st ? tp('HANDOFF.md has only its status line') : tp('HANDOFF.md is empty')),
      ].filter(Boolean);
    });

    const openColumn = (colId) => openPanel((m, close) => {
      const col = m.cols.find((c) => c.id === colId);
      if (!col) return [h('div', 'session-panel-head', h('span', null, tp('Work tracks')), close), h('p', 'wt-subject', tp('This section is no longer shown'))];
      return [
        h('div', 'session-panel-head', h('span', null, col.name), close),
        h('h2', null, tpv('{n} tracks', { n: col.tracks.length })),
        ...col.tracks.map((t) => rowEl(t, () => openTrack(colId, keyOf(t)))),
        !col.tracks.length ? h('div', 'wt-empty', tpv('No updates in {days} days', { days })) : null,
        col.notRead ? h('div', 'wt-quiet', tpv('{n} older branches not read (over the branch limit)', { n: col.notRead })) : null,
        col.quiet.length ? h('div', 'wt-quiet', tp('Quiet') + ': ' + col.quiet.join(', ')) : null,
        col.waiting.length ? h('div', 'wt-quiet', tp('Waiting for GitHub') + ': ' + col.waiting.join(', ')) : null,
      ].filter(Boolean);
    });

    const openErrors = () => openPanel((m, close) => [
      h('div', 'session-panel-head', h('span', null, tp('Work tracks')), close),
      h('h2', null, tp('Problems')),
      m.errors.length ? h('div', 'wt-errors', ...m.errors.map((e) => h('div', null, e))) : h('p', 'wt-subject', tp('No problems now')),
    ]);

    // ---------------------------------------------------------------- the widget
    const render = () => {
      // ages are shown in minutes: draw again when the minute changes or the size changes, not on every tick
      const key = JSON.stringify([data, failed, Math.floor(agentNow() / 60000), box.clientWidth, box.clientHeight]);
      if (key === lastKey) return;
      lastKey = key;
      const title = h('div', 'w-title', tp('Work tracks'));
      const m = model();
      if (!m) {
        if (dialog) dialog.dismiss(); // the list it showed is gone (agent restarted, widget turned off)
        if (!data) box.replaceChildren(h('div', 'empty', failed ? tp('Agent not reachable') : tp('Loading…')));
        else if (!data.enabled) box.replaceChildren(title, h('div', 'empty', tp('Name your sections in this widget’s settings')));
        else box.replaceChildren(title, ...(data.configErrors || []).map((e) => h('div', 'st-error', e)), h('div', 'empty', tp('Asking GitHub…')));
        return;
      }
      if (dialog) dialog.refresh();
      const counts = h('span', 'st-count',
        m.need ? h('span', 'wt-need', tpv('{n} need you', { n: m.need })) : null, m.need ? ' · ' : null,
        tpv('{active} active · {total} in {days} days', { active: m.active, total: m.total, days }));
      let bang = null;
      if (m.errors.length) {
        bang = h('button', 'wt-bang', '!');
        bang.setAttribute('aria-label', tpv('{n} problems', { n: m.errors.length }));
        bang.addEventListener('click', () => { haptic(); openErrors(); });
      }
      const top = h('div', 'wt-top', title, counts, bang);
      if (!m.cols.length) { box.replaceChildren(top, h('div', 'wt-empty', tpv('No updates in {days} days', { days }))); return; }
      const board = layout === 'board' || (layout === 'auto' && box.clientWidth >= 560 && m.cols.length <= 4);
      box.replaceChildren(top, board ? boardEl(m) : summaryEl(m));
    };

    // one column per section; what does not fit becomes "+n more" (blocked rows sort first, so they are the ones shown)
    const boardEl = (m) => {
      const n = m.cols.length;
      const grid = h('div', 'wt-board');
      grid.style.gridTemplateColumns = `repeat(${n}, minmax(0, 1fr))`;
      const height = Math.max(ROW_H, box.clientHeight - 18 - 34);
      // task chips only where the branch name still has room: none under 220 px a column, one under 300
      const colW = (box.clientWidth - 24 - 10 * (n - 1)) / n;
      const chips = colW >= 300 ? 2 : colW >= 220 ? 1 : 0;
      for (const c of m.cols) {
        const need = c.tracks.filter((t) => t.blocked).length;
        const head = h('button', 'wt-colhead', h('b', null, c.name),
          h('span', 'wt-n', need ? h('span', 'wt-need', tpv('{n} need you', { n: need })) : null, need ? ' · ' : null, String(c.tracks.length)));
        head.addEventListener('click', () => { haptic(); openColumn(c.id); });
        const footer = [c.quiet.length ? tp('Quiet') + ': ' + c.quiet.join(', ') : null,
          c.waiting.length ? tp('Waiting for GitHub') + ': ' + c.waiting.join(', ') : null].filter(Boolean);
        const free = height - 30 - footer.length * 18;
        const all = c.tracks.length <= Math.floor(free / ROW_H) && !c.notRead;
        const shown = all ? c.tracks : c.tracks.slice(0, Math.max(1, Math.floor((free - 18) / ROW_H)));
        const rest = c.tracks.length - shown.length;
        const restNeed = c.tracks.slice(shown.length).filter((t) => t.blocked).length;
        let more = null;
        if (rest || c.notRead) {
          more = h('div', 'wt-more', [rest ? tpv('+{n} more', { n: rest }) : null, restNeed ? tpv('{n} need you', { n: restNeed }) : null,
            c.notRead ? tpv('{n} not read', { n: c.notRead }) : null].filter(Boolean).join(' · '));
          more.addEventListener('click', () => { haptic(); openColumn(c.id); });
        }
        grid.append(h('div', 'wt-col', head,
          ...shown.map((t) => rowEl(t, () => openTrack(c.id, keyOf(t)), chips)),
          !c.tracks.length ? h('div', 'wt-empty', c.empty ? tp('No repositories in this section') : tpv('Nothing in {days} days', { days })) : null,
          more, ...footer.map((f) => h('div', 'wt-quiet', f))));
      }
      return grid;
    };

    // small or upright: one line per section, then the tracks that need you, then the rest in board order
    const summaryEl = (m) => {
      const out = h('div', 'wt-sum');
      for (const c of m.cols) {
        const need = c.tracks.filter((t) => t.blocked).length;
        const newest = c.tracks.reduce((a, t) => Math.min(a, t.age), Infinity);
        const row = h('div', 'wt-sumrow', h('b', null, c.name),
          h('span', 'wt-n', need ? h('span', 'wt-need', tpv('{n} need you', { n: need })) : null, need ? ' · ' : null,
            String(c.tracks.length) + (newest < Infinity ? ' · ' + shortAge(newest) : '')));
        row.addEventListener('click', () => { haptic(); openColumn(c.id); });
        out.append(row);
      }
      // a section line is 36 px + 1 px border + 2 px gap, a track 46 px + 2 px gap
      const room = Math.max(0, Math.floor((box.clientHeight - 18 - 34 - m.cols.length * 39) / (ROW_H + 2)));
      const picks = m.cols.flatMap((c) => c.tracks.map((t) => ({ c, t }))).sort((a, b) => compare(a.t, b.t)).slice(0, room);
      // the board's rule: no chips where the branch name would have no room
      const w = box.clientWidth - 24;
      const chips = w >= 420 ? 2 : w >= 220 ? 1 : 0;
      for (const { c, t } of picks) out.append(rowEl(t, () => openTrack(c.id, keyOf(t)), chips));
      return out;
    };

    const tick = every(30_000, async () => { const ok = await load(); render(); return ok; }, 15_000);
    return { update: () => { tick(); render(); } };
  },
};

import { API, PANEL_HEADERS, agentClock, ago, api, bridge, curPage, en, h, haptic, pages, sentryStatus, toast, tp } from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

// ---------------------------------------------------------------- Sentry
// One phone used as a security camera (docs/SENTRY.md): armed or not, its latest photo and its last events, with Arm /
// Disarm and Take photo. Everything shown comes from the agent (/api/sentry/*), so the widget looks the same on any phone
// or in a browser. On the phone it is about (option "device" empty: this phone) the buttons also start and stop the
// camera service through the app, which Android 14 allows only while the panel is on screen. On a phone showing another
// phone the widget only views it: the computer takes commands from a phone for that phone itself only, so the buttons
// are left out there. The photo is fetched with the panel's headers and shown from a blob URL, never an <img src>
// pointing at the agent.

const eventName = (type) => ({
  armed: tp('Armed'), disarmed: tp('Disarmed'), motion: tp('Motion'), tamper: tp('Moved'), light: tp('Light'),
  proximity: tp('Proximity'), battery: tp('Battery'), error: tp('Problem'), snapshot: tp('Photo'),
})[type] || String(type || '');

// a stored photo's reason, as the agent logs it with the photo (its "snapshot" entry)
const photoReason = (reason) => ({ motion: tp('Motion'), tamper: tp('Moved'), request: tp('Requested') })[reason] || '';

function eventValue(e) {
  const v = Number(e.value);
  const has = e.value != null && Number.isFinite(v);
  switch (e.type) {
    case 'motion': return has ? `${Math.round(v * 100)} %` : '';
    case 'light': return has ? `${Math.round(v)} lx` : '';
    case 'battery': return has ? `${Math.round(v)} %` : '';
    case 'proximity': return has ? (v ? tp('Near') : tp('Far')) : '';
    case 'error': return typeof e.detail === 'string' ? e.detail : '';
    case 'snapshot': return photoReason(e.detail);
    default: return '';
  }
}

/** An agent timestamp as "2 min ago" on this phone's clock (the computer's clock and the phone's may differ). */
const agentAgo = (ts) => ago(Date.now() - Math.max(0, agentClock() - ts));

W.sentry = {
  needs: ['tick'],
  create(box, { o, page }) {
    const name = h('span', 'sn-name');
    const state = h('span', 'sn-state');
    const img = h('img', 'sn-img');
    img.alt = '';
    const note = h('div', 'sn-note');
    const armBtn = h('button', 'sn-btn sn-arm');
    const shotBtn = h('button', 'sn-btn', tp('Take photo'));
    const hint = h('div', 'sn-hint');
    const list = h('div', 'sn-events');
    const btns = h('div', 'sn-btns', armBtn, shotBtn);
    const showEvents = o.showEvents !== false;
    box.append(
      h('div', 'w-title', en('Sentry'), name, state),
      h('div', 'sn-photo', img, note),
      hint,
      btns,
    );
    if (showEvents) box.append(list);

    let alive = true, busy = false, entry = null, want = '', photoKey = '', photoAt = 0, eventsKey = '', url = null, inflight = null;
    const visible = () => alive && box.isConnected && !document.hidden && !document.body.classList.contains('night')
      && pages[curPage] === page && !box.closest('.stack-item:not(.active)');
    const mine = () => sentryStatus();
    // the option names a phone by its id; empty (or "this") is the phone this panel runs on
    const chosen = () => (o.device && o.device !== 'this' ? String(o.device) : '');
    const isThis = () => { const m = mine(); return !!m?.device && m.device === want; };
    // on a phone, another phone's widget: the computer refuses its commands (a phone commands only itself)
    const viewOnly = () => !!mine()?.device && !!want && !isThis();
    const say = (text) => { note.textContent = text || ''; note.hidden = !text; };
    const clearPhoto = () => {
      img.removeAttribute('src');
      img.hidden = true;
      if (url) { URL.revokeObjectURL(url); url = null; }
    };
    clearPhoto();

    function render() {
      const m = mine();
      const here = isThis();
      // the agent judges it by any request from the phone, its panel's included (see SentryService.Status)
      const offline = !!entry && !here && entry.online === false;
      // this phone shows what its camera really does: the computer may say armed while the camera could not start
      const armed = here && m ? !!m.armed : entry?.armed === true;
      const watching = viewOnly();
      name.textContent = entry?.name || entry?.model || '';
      state.textContent = !want ? '' : offline ? tp('Offline') : armed ? tp('Armed') : tp('Disarmed');
      state.className = 'sn-state' + (offline ? ' off' : armed ? ' on' : '');
      armBtn.textContent = armed ? tp('Disarm') : tp('Arm');
      armBtn.dataset.armed = armed ? '1' : '';
      armBtn.disabled = shotBtn.disabled = busy || !want || watching;
      btns.hidden = watching;
      let why = '';
      if (watching) why = tp('Only that phone or the computer can arm it or take a photo');
      else if (here && m.permission === 'denied') why = tp('Allow the camera for PhoneBox in Android’s settings to use Sentry here');
      else if (here && m.running && m.cameraOk === false) why = tp('The camera is not available');
      hint.textContent = why;
      hint.hidden = !why;
    }

    async function loadPhoto() {
      const ctl = new AbortController();
      inflight = ctl;
      let late;
      const deadline = new Promise((_, fail) => { late = setTimeout(() => { ctl.abort(); fail(new Error('timeout')); }, 10_000); });
      deadline.catch(() => {});
      try {
        const r = await Promise.race([fetch(`${API}/sentry/snapshot/latest?device=${encodeURIComponent(want)}`,
          { cache: 'no-store', headers: PANEL_HEADERS, signal: ctl.signal }), deadline]);
        if (r.status === 404) { clearPhoto(); say(tp('No photo yet')); return; }
        if (!r.ok) throw new Error('HTTP ' + r.status);
        const blob = await Promise.race([r.blob(), deadline]);
        if (!alive) return;
        const next = URL.createObjectURL(blob);
        img.src = next;
        img.hidden = false;
        if (url) URL.revokeObjectURL(url);
        url = next;
        say('');
      } finally { clearTimeout(late); if (inflight === ctl) inflight = null; }
    }

    async function loadEvents() {
      const events = await api(`/sentry/events?device=${encodeURIComponent(want)}&limit=20`, 'GET', 5000);
      if (!alive) return;
      const rows = (Array.isArray(events) ? events : []).filter((e) => e && typeof e === 'object').map((e) => {
        const at = Number(e.receivedAt ?? e.at);
        return h('div', 'sn-ev sn-' + String(e.type || '').replace(/[^a-z]/g, ''),
          h('span', 'sn-ev-t', eventName(e.type)), h('span', 'sn-ev-v', eventValue(e)),
          h('span', 'sn-ev-a', Number.isFinite(at) && at > 0 ? agentAgo(at) : ''));
      });
      list.replaceChildren(...(rows.length ? rows : [h('div', 'sn-ev-none', tp('No events yet'))]));
    }

    async function load() {
      if (!visible()) return;
      let phones;
      try { phones = await api('/sentry/status', 'GET', 5000); } catch (_) {
        say(tp('Agent not reachable'));
        return false;
      }
      if (!alive) return;
      phones = Array.isArray(phones) ? phones.filter((p) => p && typeof p.device === 'string') : [];
      // a browser panel has no phone of its own: with only one phone running Sentry, that one
      want = chosen() || mine()?.device || (phones.length === 1 ? phones[0].device : '');
      entry = phones.find((p) => p.device === want) || null;
      render();
      if (!want) { clearPhoto(); say(tp('Choose a phone in this widget’s settings')); list.replaceChildren(); return; }
      const key = `${want}|${entry?.snapshotCount}|${JSON.stringify(entry?.lastEvent ?? null)}`;
      // the count stops growing once the agent keeps its maximum, so look again now and then even without a change
      if (key !== photoKey || Date.now() - photoAt > 30_000) {
        photoKey = key;
        photoAt = Date.now();
        try { await loadPhoto(); } catch (_) { photoKey = ''; }
      }
      if (showEvents && key !== eventsKey) {
        eventsKey = key;
        try { await loadEvents(); } catch (_) { eventsKey = ''; }
      }
    }
    const tick = every(5000, load, 10_000);
    const soon = (ms) => setTimeout(() => { if (alive) { photoKey = eventsKey = ''; load(); } }, ms);

    /** POST to the agent for the chosen phone, then [after] on this phone itself; false when it did not go through. */
    async function act(path, after) {
      if (busy || !want || viewOnly()) return false;
      busy = true;
      haptic();
      render();
      try {
        await api(`/sentry/${path}?device=${encodeURIComponent(want)}`, 'POST', 8000);
        if (isThis() && bridge?.sentryStatus) await after();
        return true;
      } catch (e) {
        // a 403 says why (Sentry off, or a phone commanding another): the agent's words, untranslated, beat a guess
        const why = e?.status === 403 && typeof e.error === 'string' && e.error && e.error !== 'off' ? e.error : '';
        toast(why || (e?.status ? tp('The computer refused. Is Sentry on in its settings?') : tp('Agent not reachable')), 'err');
        return false;
      } finally {
        busy = false;
        render();
        soon(1500);
      }
    }

    // On this phone the app is told directly, not only through the computer's push: the first arm or photo here is what
    // asks Android for the camera, which a push never does (main.js sentrySync).
    armBtn.addEventListener('click', () => {
      if (armBtn.dataset.armed) {
        // the camera on this phone goes off at once, even with the computer out of reach (it hears of it from the queue)
        if (isThis() && bridge?.sentryDisarm) bridge.sentryDisarm();
        act('disarm', () => {});
      }
      else act('arm', async () => {
        const s = await api('/sentry/state', 'GET', 6000);
        if (s && s.enabled === false) throw Object.assign(new Error('Sentry is off'), { status: 409 });
        bridge.sentryArm(JSON.stringify(s && typeof s === 'object' ? s : {}));
      });
    });
    shotBtn.addEventListener('click', async () => {
      const done = await act('snapshot', async () => {
        const id = (await api('/sentry/state', 'GET', 6000))?.snapshotRequest;
        bridge.sentrySnapshot(typeof id === 'string' || typeof id === 'number' ? String(id) : '');
      });
      if (!done) return;
      toast(tp('Photo requested'));
      soon(5000);
      soon(12_000);
    });

    const onStatus = () => { render(); soon(1000); };
    document.addEventListener('pb-sentry', onStatus);
    render();

    return {
      update() { if (visible()) tick(); },
      destroy() {
        alive = false;
        document.removeEventListener('pb-sentry', onStatus);
        if (inflight) inflight.abort();
        clearPhoto();
      },
    };
  },
};

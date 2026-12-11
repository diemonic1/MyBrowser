// MyBrowser: служебная страница расширения. Живёт в скрытой странице MyBrowser (iframe) и передаёт сообщения
// между расширением (chrome.runtime) и программой (postMessage родителю). Обработчики самого расширения
// служебных сообщений не видят — их отфильтровывает shim.js.
(() => {
  'use strict';
  const HOST = 'https://mybrowser-bridge.internal';
  const token = location.hash.slice(1);
  if (!token || window.parent === window) return;
  let state = null;
  let seq = 0;
  const pending = new Map();
  const LISTEN_KEY = '__mybrowser_listen';
  let listen = {};
  try { listen = JSON.parse(localStorage.getItem(LISTEN_KEY) || '{}') || {}; } catch (e) { listen = {}; }

  const toHost = (m) => window.parent.postMessage({ token, m }, HOST);

  function currentFor(cw) {
    if (!state) return null;
    if (cw != null) {
      const t = state.tabs[cw];
      if (t) return t.vw;
      const owner = state.popups[cw];
      if (owner != null) return owner;
    }
    return state.focused;
  }

  // Событие от программы — в service worker и страницы расширения (будит service worker).
  function deliver(kind, data) {
    try {
      const p = chrome.runtime.sendMessage({ __mb: { t: 'event', kind, data } });
      if (p && p.catch) p.catch(() => {});
    } catch (e) { /* расширение перезагружается */ }
  }

  window.addEventListener('message', (e) => {
    if (e.origin !== HOST || e.source !== window.parent || !e.data || e.data.token !== token) return;
    const m = e.data.m || {};
    if (m.t === 'res') {
      const done = pending.get(m.rid);
      if (done) { pending.delete(m.rid); done(m); }
    } else if (m.t === 'state') {
      state = m.state;
    } else if (m.t === 'event') {
      // Переключение вкладок и окон — только тем, кто подписан (чтобы не будить service worker зря).
      if ((m.kind === 'tabActivated' || m.kind === 'windowFocus') && !listen[m.kind]) return;
      deliver(m.kind, m.data);
    }
  });

  chrome.runtime.onMessage.addListener((msg, sender, respond) => {
    const x = msg && msg.__mb;
    if (!x || sender.id !== chrome.runtime.id) return undefined;
    if (x.t === 'report') {
      if (x.kind === 'listen' && x.data && x.data.kind && !listen[x.data.kind]) {
        listen[x.data.kind] = true;
        try { localStorage.setItem(LISTEN_KEY, JSON.stringify(listen)); } catch (e) { /* нет */ }
      }
      toHost({ t: 'report', kind: x.kind, data: x.data, from: sender.url || '' });
      return undefined;
    }
    if (x.t !== 'req') return undefined;
    if (x.op === 'state') {
      respond(state ? { ok: true, result: Object.assign({}, state, { current: currentFor(x.cw) }) } : { ok: false, error: 'no state' });
      return undefined;
    }
    const rid = ++seq;
    pending.set(rid, (r) => respond(r.ok ? { ok: true, result: r.result } : { ok: false, error: r.error || 'Ошибка' }));
    toHost({ t: 'req', rid, op: x.op, args: x.args || {}, cw: x.cw == null ? null : x.cw, from: sender.url || '' });
    return true;
  });

  toHost({ t: 'ready', listen });
  // Service worker мог выставить значок и бейдж раньше, чем загрузилась эта страница, — пусть повторит.
  deliver('announce', {});
})();

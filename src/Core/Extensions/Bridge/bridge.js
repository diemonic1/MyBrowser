// MyBrowser: the extension service page. Lives in a hidden MyBrowser page (iframe) and passes messages
// between the extension (chrome.runtime) and the program (postMessage to the parent). The extension's own handlers
// do not see service messages: shim.js filters them out.
(() => {
  'use strict';
  const HOST = 'https://mybrowser-bridge.internal';
  const token = location.hash.slice(1);
  if (!token || window.parent === window) return;
  let state = null;
  const waiting = []; // asked before MyBrowser sent the first state
  let seq = 0;
  const pending = new Map();
  const LISTEN_KEY = '__mybrowser_listen';
  let listen = {};
  try { listen = JSON.parse(localStorage.getItem(LISTEN_KEY) || '{}') || {}; } catch (e) { listen = {}; }

  const toHost = (m) => window.parent.postMessage({ token, m }, HOST);

  // The extension's chrome.contextMenus items (see shim.js). Kept here between runs: in Chrome they are created
  // once (usually in runtime.onInstalled), and must remain after the program restarts.
  const MENU_KEY = '__mybrowser_menus';
  // The extension was updated: as in Chrome, old items are not carried over (the new version creates its own).
  const version = (() => { try { return chrome.runtime.getManifest().version || ''; } catch (e) { return ''; } })();
  let menus = [];
  try {
    const saved = JSON.parse(localStorage.getItem(MENU_KEY) || 'null');
    if (saved && saved.v === version && Array.isArray(saved.items)) menus = saved.items;
  } catch (e) { menus = []; }
  const sameId = (a, b) => String(a) === String(b);
  function menusChanged() {
    try { localStorage.setItem(MENU_KEY, JSON.stringify({ v: version, items: menus })); } catch (e) { /* none */ }
    toHost({ t: 'report', kind: 'menus', data: { items: menus } });
  }
  function menuOp(a) {
    const find = (id) => menus.findIndex((x) => sameId(x.id, id));
    switch (a.op) {
      case 'create': {
        const item = a.item || {};
        if (item.parentId !== undefined && find(item.parentId) < 0) throw new Error('Cannot find menu item with id ' + item.parentId);
        const i = find(item.id);
        // The same id again (the extension was reloaded, onInstalled creates it anew): the item is replaced.
        if (i >= 0) menus[i] = item; else menus.push(item);
        break;
      }
      case 'update': {
        const i = find(a.id);
        if (i < 0) throw new Error('Cannot find menu item with id ' + a.id);
        menus[i] = Object.assign({}, menus[i], a.item || {});
        break;
      }
      case 'remove': {
        if (find(a.id) < 0) throw new Error('Cannot find menu item with id ' + a.id);
        const gone = new Set([String(a.id)]);
        for (let grew = true; grew;) {
          grew = false;
          for (const x of menus) if (x.parentId !== undefined && gone.has(String(x.parentId)) && !gone.has(String(x.id))) { gone.add(String(x.id)); grew = true; }
        }
        menus = menus.filter((x) => !gone.has(String(x.id)));
        break;
      }
      case 'removeAll':
        menus = [];
        break;
      default:
        throw new Error('Unknown menu op');
    }
    menusChanged();
  }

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

  // An event from the program goes to the service worker and extension pages (wakes the service worker).
  function deliver(kind, data) {
    try {
      const p = chrome.runtime.sendMessage({ __mb: { t: 'event', kind, data } });
      if (p && p.catch) p.catch(() => {});
    } catch (e) { /* the extension is reloading */ }
  }

  window.addEventListener('message', (e) => {
    if (e.origin !== HOST || e.source !== window.parent || !e.data || e.data.token !== token) return;
    const m = e.data.m || {};
    if (m.t === 'res') {
      const done = pending.get(m.rid);
      if (done) { pending.delete(m.rid); done(m); }
    } else if (m.t === 'state') {
      state = m.state;
      // Extension pages ask about this immediately (chrome.extension.inIncognitoContext), they have no time to wait for an answer.
      if (state.incognito) { try { localStorage.setItem('__mybrowser_incognito', '1'); } catch (e) { /* none */ } }
      for (const answer of waiting.splice(0)) answer();
    } else if (m.t === 'event') {
      // Tab and window switching only to subscribers (so as not to wake the service worker for nothing).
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
        try { localStorage.setItem(LISTEN_KEY, JSON.stringify(listen)); } catch (e) { /* none */ }
      }
      toHost({ t: 'report', kind: x.kind, data: x.data, from: sender.url || '' });
      return undefined;
    }
    if (x.t !== 'req') return undefined;
    if (x.op === 'menuInit') {
      // Items of this version have never arrived yet (the extension was installed before MyBrowser learned menus):
      // shim.js replays runtime.onInstalled once, so that the extension creates them.
      let seen = false;
      try { const saved = JSON.parse(localStorage.getItem(MENU_KEY) || 'null'); seen = !!(saved && saved.v === version); } catch (e) { /* none */ }
      if (!seen) menusChanged();
      respond({ ok: true, result: !seen });
      return undefined;
    }
    if (x.op === 'menu') {
      try { menuOp(x.args || {}); respond({ ok: true, result: null }); } catch (e) { respond({ ok: false, error: e.message }); }
      return undefined;
    }
    if (x.op === 'state') {
      const answer = () => respond({ ok: true, result: Object.assign({}, state, { current: currentFor(x.cw) }) });
      if (state) { answer(); return undefined; }
      waiting.push(answer);
      return true;
    }
    const rid = ++seq;
    pending.set(rid, (r) => respond(r.ok ? { ok: true, result: r.result } : { ok: false, error: r.error || 'Error' }));
    toHost({ t: 'req', rid, op: x.op, args: x.args || {}, cw: x.cw == null ? null : x.cw, from: sender.url || '' });
    return true;
  });

  toHost({ t: 'ready', listen });
  if (menus.length) toHost({ t: 'report', kind: 'menus', data: { items: menus } });
  // The service worker may have set the icon and badge before this page loaded, let it repeat.
  deliver('announce', {});
})();

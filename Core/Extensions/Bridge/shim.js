// MyBrowser: прослойка для расширений. Подключается первой в service worker и на всех страницах расширения
// (попап, настройки, offscreen). В WebView2 у расширений нет интерфейса браузера: значков, попапов, вкладок
// окна. Здесь вызовы, которые сам движок не выполняет (или выполняет не так), уходят в MyBrowser через
// служебную страницу mybrowser-shim/bridge.html. Остальное работает как есть.
(() => {
  'use strict';
  if (self.__mybrowserShim) return;
  self.__mybrowserShim = true;
  const C = self.chrome;
  if (!C || !C.runtime || !C.runtime.id) return; // песочница и обычные страницы: API расширения нет

  const IS_SW = typeof ServiceWorkerGlobalScope !== 'undefined' && self instanceof ServiceWorkerGlobalScope;
  const isMb = (m) => !!(m && typeof m === 'object' && m.__mb);
  const log = (...a) => { try { console.debug('[MyBrowser]', ...a); } catch (e) { /* ничего */ } };

  // ───────── служебное ─────────

  function setProp(obj, name, value) {
    if (!obj) return;
    try { obj[name] = value; } catch (e) { /* ниже */ }
    if (obj[name] !== value) {
      try { Object.defineProperty(obj, name, { value, configurable: true, writable: true }); } catch (e) { log('cannot patch', name, e); }
    }
  }

  // Наши сообщения не должны попадать в обработчики самого расширения.
  function filterEvent(ev, skip) {
    if (!ev || typeof ev.addListener !== 'function') return;
    const map = new WeakMap();
    const add = ev.addListener.bind(ev), rem = ev.removeListener.bind(ev), has = ev.hasListener.bind(ev);
    setProp(ev, 'addListener', function (fn, ...rest) {
      if (typeof fn !== 'function') return add(fn, ...rest);
      let w = map.get(fn);
      if (!w) { w = function (...a) { if (skip(...a)) return undefined; return fn.apply(this, a); }; map.set(fn, w); }
      return add(w, ...rest);
    });
    setProp(ev, 'removeListener', (fn) => rem(map.get(fn) || fn));
    setProp(ev, 'hasListener', (fn) => has(map.get(fn) || fn));
  }
  const hostEvents = {};
  const rawAddMessage = C.runtime.onMessage.addListener.bind(C.runtime.onMessage);
  filterEvent(C.runtime.onMessage, (m) => isMb(m));

  // Своё событие (вместо события движка, которое здесь не срабатывает).
  function makeEvent(onFirst) {
    const list = [];
    return {
      list,
      api: {
        addListener(fn) { if (typeof fn === 'function' && !list.includes(fn)) { list.push(fn); if (list.length === 1 && onFirst) onFirst(); } },
        removeListener(fn) { const i = list.indexOf(fn); if (i >= 0) list.splice(i, 1); },
        hasListener(fn) { return list.includes(fn); },
        hasListeners() { return list.length > 0; },
      },
      fire(...a) { for (const fn of list.slice()) { try { fn(...a); } catch (e) { console.error(e); } } },
    };
  }

  // Вызов в стиле chrome.*: с колбэком последним аргументом или с Promise.
  function api(fn) {
    return function (...a) {
      const cb = typeof a[a.length - 1] === 'function' ? a.pop() : null;
      const p = Promise.resolve().then(() => fn(...a));
      if (!cb) return p;
      p.then((v) => { try { cb(v); } catch (e) { console.error(e); } }, (e) => withLastError(e, cb));
      return undefined;
    };
  }
  function withLastError(e, cb) {
    const message = (e && e.message) || String(e);
    let patched = false;
    try { Object.defineProperty(C.runtime, 'lastError', { configurable: true, get: () => ({ message }) }); patched = true; } catch (x) { /* нет */ }
    try { cb(); } catch (x) { console.error(x); }
    if (patched) { try { delete C.runtime.lastError; } catch (x) { /* нет */ } }
  }

  let myWindow = null; // окно движка этой страницы (у service worker — нет)
  const myWindowReady = IS_SW || !C.windows ? Promise.resolve() :
    new Promise((res) => { try { C.windows.getCurrent((w) => { void C.runtime.lastError; myWindow = w ? w.id : null; res(); }); } catch (e) { res(); } });

  let stateMemo = null, stateAt = 0; // см. state()
  // Запрос к MyBrowser через служебную страницу.
  async function req(op, args, timeout) {
    if (op !== 'state') stateMemo = null; // действие могло поменять вкладки — следующее состояние свежее
    await myWindowReady;
    return new Promise((resolve, reject) => {
      let done = false;
      const t = setTimeout(() => { if (!done) { done = true; reject(new Error('MyBrowser не ответил (' + op + ')')); } }, timeout || 15000);
      try {
        C.runtime.sendMessage({ __mb: { t: 'req', op, args: args || {}, cw: myWindow } }, (r) => {
          const err = C.runtime.lastError;
          if (done) return;
          done = true; clearTimeout(t);
          if (err || !r) reject(new Error(err ? err.message : 'MyBrowser не ответил (' + op + ')'));
          else if (r.ok) resolve(r.result);
          else reject(new Error(r.error || 'Ошибка'));
        });
      } catch (e) { done = true; clearTimeout(t); reject(e); }
    });
  }
  // Сообщение в MyBrowser без ответа (значок, бейдж, подписки на события). Последнее каждого вида
  // запоминается: служебная страница могла ещё не загрузиться — по её просьбе (announce) всё уходит заново.
  const sent = new Map();
  function report(kind, data, key) {
    const json = JSON.stringify(data);
    const k = kind + '|' + (key || json);
    const prev = sent.get(k);
    sent.set(k, { kind, data, json });
    // То же значение, что уже ушло (бейдж выставляют каждую секунду), — не слать заново.
    if (prev && prev.json === json) return;
    send(kind, data);
  }
  function send(kind, data) {
    try {
      const p = C.runtime.sendMessage({ __mb: { t: 'report', kind, data: data || {} } });
      if (p && p.catch) p.catch(() => {});
    } catch (e) { /* служебной страницы нет — не страшно */ }
  }

  // ───────── инкогнито ─────────
  // Движок о нём не знает: у инкогнито просто своя папка. Страницам расширения это известно сразу (пометку оставляет служебная
  // страница), service worker — с первым состоянием от MyBrowser.

  const INCOGNITO_KEY = '__mybrowser_incognito';
  let incognito = false;
  if (!IS_SW) { try { incognito = localStorage.getItem(INCOGNITO_KEY) === '1'; } catch (e) { /* нет */ } }
  if (C.extension) {
    const E = C.extension;
    try { Object.defineProperty(E, 'inIncognitoContext', { configurable: true, enumerable: true, get: () => incognito }); } catch (e) { log('cannot patch inIncognitoContext', e); }
    if (typeof E.isAllowedIncognitoAccess === 'function') {
      const allowed = E.isAllowedIncognitoAccess.bind(E);
      setProp(E, 'isAllowedIncognitoAccess', api(async () => {
        await state();
        return incognito || allowed();
      }));
    }
  }

  // Страница прощания: при удалении расширения движок открыл бы её своим окном. Из инкогнито расширение убирается каждый раз, когда снимают
  // галочку или меняют профиль, — там адрес движку не передаётся. Service worker запускается раньше служебной страницы, и пока не известно,
  // инкогнито ли это, адрес ждёт; само расширение не ждёт.
  if (typeof C.runtime.setUninstallURL === 'function') {
    const setUrl = C.runtime.setUninstallURL.bind(C.runtime);
    let last = 0;
    setProp(C.runtime, 'setUninstallURL', api((url) => {
      const mine = ++last;
      (async () => {
        for (let i = 0; i < 30 && mine === last && !incognito; i++) {
          const st = await state();
          if (st) { if (!st.incognito && mine === last) await setUrl(url); return; }
          await new Promise((r) => setTimeout(r, 1000));
        }
      })().catch((e) => log('setUninstallURL', e));
    }));
  }

  const abs = (u) => { try { return new URL(u, location.href).href; } catch (e) { return u; } };

  // ───────── вкладки и окна ─────────
  // В WebView2 каждая страница — отдельная «вкладка» в своём «окне». MyBrowser сообщает, какие из них
  // настоящие вкладки и какое окно браузера им соответствует (state), и здесь поля вкладок исправляются.

  const T = C.tabs, W = C.windows;
  const nt = T ? {
    query: T.query.bind(T), get: T.get.bind(T), update: T.update.bind(T),
    onCreated: T.onCreated, onUpdated: T.onUpdated, onRemoved: T.onRemoved,
  } : null;
  const lastWin = new Map(); // tabId → окно MyBrowser (для onRemoved)

  // Несколько обработчиков одного события (onUpdated и т.п.) в течение ~50 мс получают одно и то же состояние — один запрос.
  function state() {
    const now = Date.now();
    if (stateMemo && now - stateAt < 50) return stateMemo;
    stateAt = now;
    const p = stateMemo = req('state', {}, 4000).catch(() => null);
    p.then((st) => {
      if (st) incognito = !!st.incognito;
      else if (stateMemo === p) stateMemo = null; // неудачу не запоминать
    });
    return p;
  }
  function fixTab(t, st) {
    if (!t || !st) return t;
    const s = st.tabs[t.windowId];
    if (!s) return t;
    const fixed = Object.assign({}, t, { incognito: !!st.incognito, windowId: s.vw, active: !!s.active, highlighted: !!s.active, selected: !!s.active, index: s.index });
    lastWin.set(t.id, s.vw);
    return fixed;
  }
  const isListed = (t, st) => !!st.tabs[t.windowId];
  async function nativeOne(windowId) {
    const list = await nt.query({ windowId });
    return list[0];
  }
  // windowId от расширения — окно MyBrowser (как в исправленных вкладках); «текущее» — то, где расширение вызвали.
  // У sender.tab (сообщения, порты) номер окна остаётся номером движка — расширение передаёт его сюда, переводим в окно MyBrowser.
  function realWindow(vw, st) {
    if (vw === undefined || vw === null) return null;
    if (W && vw === W.WINDOW_ID_CURRENT) return st.current;
    if (st.wins && st.wins.some((w) => w.id === vw)) return vw;
    if (st.tabs && st.tabs[vw]) return st.tabs[vw].vw;
    if (st.popups && st.popups[vw] != null) return st.popups[vw];
    return vw;
  }

  if (T && nt) {
    setProp(T, 'query', api(async (q) => {
      q = Object.assign({}, q || {});
      const st = await state();
      if (!st) return nt.query(q);
      const wantActive = q.active, wantHl = q.highlighted;
      let vw = q.windowId == null ? undefined : realWindow(q.windowId, st);
      if (q.currentWindow || q.lastFocusedWindow) vw = st.current;
      if (q.currentWindow === false || q.lastFocusedWindow === false) vw = { not: st.current };
      const wantIndex = q.index;
      delete q.active; delete q.highlighted; delete q.currentWindow; delete q.lastFocusedWindow; delete q.windowId; delete q.index;
      const wantType = q.windowType;
      delete q.windowType;
      let list = (await nt.query(q)).filter((t) => isListed(t, st)).map((t) => fixTab(t, st));
      if (typeof vw === 'number') list = list.filter((t) => t.windowId === vw);
      else if (vw && vw.not !== undefined) list = list.filter((t) => t.windowId !== vw.not);
      if (wantType) list = list.filter((t) => st.wins.some((w) => w.id === t.windowId && w.type === wantType));
      if (wantActive !== undefined) list = list.filter((t) => t.active === wantActive);
      if (wantHl !== undefined) list = list.filter((t) => t.highlighted === wantHl);
      if (wantIndex !== undefined) list = list.filter((t) => t.index === wantIndex);
      list.sort((a, b) => (a.windowId - b.windowId) || (a.index - b.index));
      return list;
    }));

    setProp(T, 'get', api(async (id) => fixTab(await nt.get(id), await state())));

    setProp(T, 'getCurrent', api(async () => {
      if (IS_SW || myWindow == null) return undefined;
      const st = await state();
      if (!st || !st.tabs[myWindow]) return undefined; // попап и окна расширения — не вкладки
      return fixTab(await nativeOne(myWindow), st);
    }));

    setProp(T, 'create', api(async (props) => {
      props = props || {};
      const st = await state();
      const w = await req('tabCreate', {
        url: props.url ? abs(props.url) : '', active: props.active !== false, vw: props.windowId != null ? realWindow(props.windowId, st || {}) : null,
        index: props.index, openerTabId: props.openerTabId,
      });
      const tab = await nativeOne(w);
      const fixed = fixTab(tab, await state());
      if (fixed && props.url && (!fixed.url || fixed.url === 'about:blank')) fixed.pendingUrl = abs(props.url);
      return fixed;
    }));

    setProp(T, 'duplicate', api(async (id) => {
      const t = await nt.get(id);
      return T.create({ url: t.url, active: true });
    }));

    setProp(T, 'remove', api(async (ids) => {
      ids = Array.isArray(ids) ? ids : [ids];
      const ws = [];
      for (const id of ids) { try { ws.push((await nt.get(id)).windowId); } catch (e) { /* уже закрыта */ } }
      await req('tabRemove', { ws });
    }));

    setProp(T, 'update', api(async (a, b) => {
      let id = a, props = b;
      if (typeof a === 'object' && a !== null) { props = a; id = undefined; }
      props = Object.assign({}, props || {});
      if (id === undefined) {
        const [t] = await T.query({ active: true, currentWindow: true });
        if (!t) throw new Error('Нет активной вкладки');
        id = t.id;
      }
      const native = await nt.get(id);
      if (props.active || props.highlighted) await req('tabActivate', { w: native.windowId });
      delete props.active; delete props.highlighted; delete props.selected; delete props.pinned;
      if (props.url) props.url = abs(props.url);
      const res = Object.keys(props).length ? await nt.update(id, props) : native;
      return fixTab(res, await state());
    }));

    setProp(T, 'highlight', api(async (info) => {
      const idx = Array.isArray(info.tabs) ? info.tabs : [info.tabs];
      const q = info.windowId != null ? { windowId: info.windowId } : { currentWindow: true };
      const t = (await T.query(q)).find((x) => x.index === idx[0]);
      if (t) await T.update(t.id, { active: true });
      return W ? W.getCurrent() : undefined;
    }));

    setProp(T, 'move', api(async (ids) => {
      const list = [];
      for (const id of (Array.isArray(ids) ? ids : [ids])) list.push(await T.get(id));
      return Array.isArray(ids) ? list : list[0];
    }));

    setProp(T, 'captureVisibleTab', api(async (a, b) => {
      const opts = (typeof a === 'object' && a) ? a : (b || {});
      return req('capture', { format: opts.format || 'jpeg', quality: opts.quality });
    }));

    // События вкладок движка: исправить поля и не показывать служебные страницы и попапы.
    const wrapTabEvent = (ev, fix, now) => {
      if (!ev || typeof ev.addListener !== 'function') return;
      const map = new WeakMap();
      const add = ev.addListener.bind(ev), rem = ev.removeListener.bind(ev), has = ev.hasListener.bind(ev);
      setProp(ev, 'addListener', (fn) => {
        if (typeof fn !== 'function') return add(fn);
        let w = map.get(fn);
        if (!w) {
          const fire = (r) => { if (r) { try { fn(...r); } catch (e) { console.error(e); } } };
          w = now ? (...a) => fire(fix(null, ...a)) : async (...a) => {
            let st = await state();
            let r = st ? fix(st, ...a) : a;
            // Вкладки нет в запомненном состоянии — возможно, её только что открыли: спросить заново.
            if (st && !r) { stateMemo = null; st = await state(); r = st ? fix(st, ...a) : a; }
            fire(r);
          };
          map.set(fn, w);
        }
        return add(w);
      });
      setProp(ev, 'removeListener', (fn) => rem(map.get(fn) || fn));
      setProp(ev, 'hasListener', (fn) => has(map.get(fn) || fn));
    };
    wrapTabEvent(T.onCreated, (st, tab) => isListed(tab, st) ? [fixTab(tab, st)] : null);
    wrapTabEvent(T.onUpdated, (st, id, info, tab) => isListed(tab, st) ? [id, info, fixTab(tab, st)] : null);
    // Закрытие вкладки — сразу, без запроса состояния: пока ответ идёт, расширение считает вкладку живой, спрашивает
    // её через tabs.get и получает ошибку (Bitwarden после такой ошибки перестаёт обновлять список логинов в поле).
    wrapTabEvent(T.onRemoved, (st, id, info) => {
      const vw = lastWin.get(id);
      if (vw === undefined) return null;
      setTimeout(() => lastWin.delete(id), 0); // обработчиков может быть несколько — окно нужно каждому
      return [id, Object.assign({}, info, { windowId: vw })];
    }, true);

    // Переключение вкладок в MyBrowser движок не видит: событие присылает MyBrowser.
    const activated = makeEvent(() => report('listen', { kind: 'tabActivated' }));
    setProp(T, 'onActivated', activated.api);
    const highlighted = makeEvent(() => report('listen', { kind: 'tabActivated' }));
    setProp(T, 'onHighlighted', highlighted.api);
    hostEvents.tabActivated = async (d) => {
      const st = await state();
      let tabId = null;
      try { const t = await nativeOne(d.w); tabId = t && t.id; } catch (e) { /* нет */ }
      if (tabId == null) return;
      if (st && st.tabs[d.w]) lastWin.set(tabId, st.tabs[d.w].vw);
      activated.fire({ tabId, windowId: st ? (st.tabs[d.w] || {}).vw : d.w });
      highlighted.fire({ tabIds: [tabId], windowId: st ? (st.tabs[d.w] || {}).vw : d.w });
    };
  }

  if (W) {
    const winObj = (w, st, populate, tabs) => {
      const o = { id: w.id, focused: !!w.focused, top: w.top, left: w.left, width: w.width, height: w.height,
        incognito: !!st.incognito, type: w.type || 'normal', state: w.state || 'normal', alwaysOnTop: false, sessionId: undefined };
      if (populate) o.tabs = tabs.filter((t) => t.windowId === w.id);
      return o;
    };
    async function allWins(populate) {
      const st = await state();
      if (!st) return null;
      const tabs = populate ? await T.query({}) : [];
      return { st, list: st.wins.map((w) => winObj(w, st, populate, tabs)) };
    }
    const nw = { getAll: W.getAll.bind(W), get: W.get.bind(W), getCurrent: W.getCurrent.bind(W), getLastFocused: W.getLastFocused.bind(W) };
    const opt = (o) => (o && typeof o === 'object') ? o : {};
    setProp(W, 'getAll', api(async (o) => {
      const r = await allWins(opt(o).populate);
      return r ? r.list : nw.getAll(opt(o));
    }));
    setProp(W, 'get', api(async (id, o) => {
      const r = await allWins(opt(o).populate);
      if (!r) return nw.get(id, opt(o));
      const target = realWindow(id, r.st);
      const w = r.list.find((x) => x.id === target);
      if (!w) throw new Error('No window with id: ' + id + '.');
      return w;
    }));
    const current = api(async (o) => {
      const r = await allWins(opt(o).populate);
      if (!r) return nw.getCurrent(opt(o));
      return r.list.find((x) => x.id === r.st.current) || r.list[0];
    });
    setProp(W, 'getCurrent', current);
    setProp(W, 'getLastFocused', current);
    setProp(W, 'create', api(async (o) => {
      o = opt(o);
      const urls = Array.isArray(o.url) ? o.url : (o.url ? [o.url] : []);
      const vw = await req('windowCreate', {
        urls: urls.map(abs), type: o.type || 'normal', width: o.width, height: o.height, left: o.left, top: o.top, focused: o.focused !== false,
      });
      const r = await allWins(true);
      return r ? (r.list.find((x) => x.id === vw) || { id: vw, tabs: [] }) : { id: vw };
    }));
    setProp(W, 'remove', api(async (id) => { await req('windowRemove', { vw: realWindow(id, (await state()) || {}) }); }));
    setProp(W, 'update', api(async (id, info) => {
      info = opt(info);
      await req('windowUpdate', { vw: id === W.WINDOW_ID_CURRENT ? null : realWindow(id, (await state()) || {}), focused: info.focused, state: info.state, drawAttention: info.drawAttention });
      return W.get(id);
    }));
    const focus = makeEvent(() => report('listen', { kind: 'windowFocus' }));
    setProp(W, 'onFocusChanged', focus.api);
    hostEvents.windowFocus = (d) => focus.fire(d.vw);
  }

  // ───────── значок расширения (action) ─────────

  const A = C.action || C.browserAction;
  if (A) {
    const na = {};
    for (const k of ['setIcon', 'setBadgeText', 'setBadgeBackgroundColor', 'setBadgeTextColor', 'setTitle', 'setPopup', 'enable', 'disable', 'openPopup']) {
      if (typeof A[k] === 'function') na[k] = A[k].bind(A);
    }
    async function tabWindow(tabId) {
      if (tabId === undefined || tabId === null || !nt) return null;
      try { return (await nt.get(tabId)).windowId; } catch (e) { return null; }
    }
    async function iconPayload(details) {
      if (details.imageData) {
        let img = details.imageData;
        if (!(img instanceof ImageData)) {
          const sizes = Object.keys(img).map(Number).sort((a, b) => b - a);
          img = img[sizes.find((s) => s <= 64) || sizes[sizes.length - 1]];
        }
        try {
          const c = new OffscreenCanvas(img.width, img.height);
          c.getContext('2d').putImageData(img, 0, 0);
          const blob = await c.convertToBlob({ type: 'image/png' });
          const buf = new Uint8Array(await blob.arrayBuffer());
          let s = '';
          for (let i = 0; i < buf.length; i += 0x8000) s += String.fromCharCode.apply(null, buf.subarray(i, i + 0x8000));
          return { data: 'data:image/png;base64,' + btoa(s) };
        } catch (e) { return null; }
      }
      if (details.path) {
        let p = details.path;
        if (typeof p === 'object') {
          const sizes = Object.keys(p).map(Number).sort((a, b) => b - a);
          p = p[sizes.find((s) => s <= 64) || sizes[0]];
        }
        return { path: String(p), base: location.href };
      }
      return null;
    }
    const wrapSetter = (name, build) => {
      if (!na[name]) return;
      setProp(A, name, api(async (details) => {
        details = details || {};
        let res;
        try { res = await na[name](details); } catch (e) { if (name !== 'setIcon') throw e; }
        const w = await tabWindow(details.tabId);
        const data = await build(details);
        if (data) report('action', Object.assign({ op: name, w }, data), name + '|' + w);
        return res;
      }));
    };
    const color = (c) => Array.isArray(c) ? c : (typeof c === 'string' ? c : null);
    wrapSetter('setIcon', async (d) => { const icon = await iconPayload(d); return icon ? { icon } : null; });
    wrapSetter('setBadgeText', async (d) => ({ text: d.text == null ? null : String(d.text) }));
    wrapSetter('setBadgeBackgroundColor', async (d) => ({ color: color(d.color) }));
    wrapSetter('setBadgeTextColor', async (d) => ({ color: color(d.color) }));
    wrapSetter('setTitle', async (d) => ({ title: d.title == null ? null : String(d.title) }));
    wrapSetter('setPopup', async (d) => ({ popup: d.popup == null ? null : (d.popup ? abs(d.popup) : '') }));
    for (const name of ['enable', 'disable']) {
      if (!na[name]) continue;
      setProp(A, name, api(async (tabId) => {
        try { await na[name](tabId); } catch (e) { /* нет */ }
        const w = await tabWindow(tabId);
        report('action', { op: name, w }, 'enable|' + w);
      }));
    }
    setProp(A, 'openPopup', api(async () => { await req('openPopup', {}); }));
    setProp(A, 'getUserSettings', api(async () => ({ isOnToolbar: true })));

    const clicked = makeEvent(() => report('listen', { kind: 'actionClick' }));
    setProp(A, 'onClicked', clicked.api);
    hostEvents.actionClick = async (d) => {
      const st = await state();
      let tab = null;
      try { tab = fixTab(await nativeOne(d.w), st); } catch (e) { /* без вкладки */ }
      clicked.fire(tab || { id: -1, windowId: -1, url: '', title: '', active: true, index: 0 });
    };
  }

  // ───────── настройки, боковая панель ─────────

  setProp(C.runtime, 'openOptionsPage', api(async () => { await req('openOptions', {}); }));

  if (C.sidePanel) {
    const sp = C.sidePanel;
    const nsp = { setOptions: sp.setOptions && sp.setOptions.bind(sp), setPanelBehavior: sp.setPanelBehavior && sp.setPanelBehavior.bind(sp) };
    if (nsp.setOptions) setProp(sp, 'setOptions', api(async (o) => {
      o = o || {};
      try { await nsp.setOptions(o); } catch (e) { /* нет */ }
      const w = o.tabId != null ? (await nt.get(o.tabId).catch(() => null) || {}).windowId : null;
      report('sidePanel', { path: o.path ? abs(o.path) : undefined, enabled: o.enabled, w });
    }));
    if (nsp.setPanelBehavior) setProp(sp, 'setPanelBehavior', api(async (b) => {
      b = b || {};
      try { await nsp.setPanelBehavior(b); } catch (e) { /* нет */ }
      report('sidePanel', { openOnAction: !!b.openPanelOnActionClick });
    }));
    setProp(sp, 'open', api(async (o) => {
      o = o || {};
      const w = o.tabId != null ? (await nt.get(o.tabId).catch(() => null) || {}).windowId : null;
      await req('sidePanel', { w });
    }));
  }

  // ───────── загрузки ─────────

  if (C.downloads) {
    const D = C.downloads;
    const changed = makeEvent();
    setProp(D, 'onChanged', changed.api);
    const created = makeEvent();
    setProp(D, 'onCreated', created.api);
    hostEvents.download = (d) => changed.fire(d);
    async function toBase64(buf) {
      const bytes = new Uint8Array(buf);
      let s = '';
      for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
      return btoa(s);
    }
    setProp(D, 'download', api(async (o) => {
      o = o || {};
      const url = abs(o.url);
      const base = { filename: o.filename || '', saveAs: !!o.saveAs, conflictAction: o.conflictAction || 'uniquify' };
      let id;
      if (/^https?:/i.test(url) && (!o.method || o.method === 'GET') && !o.body) {
        id = await req('download', Object.assign({ url, headers: o.headers || [] }, base), 600000);
      } else {
        const r = await fetch(url, { method: o.method || 'GET', body: o.body, headers: (o.headers || []).reduce((h, x) => { h[x.name] = x.value; return h; }, {}) });
        const buf = await r.arrayBuffer();
        const mime = r.headers.get('content-type') || '';
        const CH = 4 * 1024 * 1024;
        const key = Math.random().toString(36).slice(2);
        for (let off = 0; off < buf.byteLength || off === 0; off += CH) {
          const last = off + CH >= buf.byteLength;
          const res = await req('downloadData', Object.assign({ key, mime, url: url.startsWith('data:') ? '' : url, data: await toBase64(buf.slice(off, off + CH)), last }, base), 600000);
          if (last) id = res;
          if (buf.byteLength === 0) break;
        }
      }
      created.fire({ id, url, filename: o.filename || '', state: 'in_progress' });
      return id;
    }));
    setProp(D, 'open', api(async (id) => { await req('downloadOpen', { id }); }));
    setProp(D, 'show', api(async (id) => { await req('downloadShow', { id }); }));
    setProp(D, 'showDefaultFolder', api(async () => { await req('downloadShow', {}); }));
    setProp(D, 'search', api(async (q) => req('downloadSearch', q || {})));
  }

  // ───────── уведомления ─────────

  if (C.notifications) {
    const N = C.notifications;
    const clicked = makeEvent(), closed = makeEvent(), button = makeEvent();
    setProp(N, 'onClicked', clicked.api);
    setProp(N, 'onClosed', closed.api);
    setProp(N, 'onButtonClicked', button.api);
    hostEvents.notification = (d) => {
      if (d.kind === 'click') clicked.fire(d.id);
      else if (d.kind === 'close') closed.fire(d.id, !!d.byUser);
      else if (d.kind === 'button') button.fire(d.id, d.index);
    };
    setProp(N, 'create', api(async (a, b) => {
      let id = a, o = b;
      if (typeof a === 'object' && a !== null) { o = a; id = ''; }
      o = Object.assign({}, o || {});
      if (o.iconUrl) o.iconUrl = abs(o.iconUrl);
      if (o.imageUrl) o.imageUrl = abs(o.imageUrl);
      return req('notify', { id: id || '', opts: o });
    }));
    setProp(N, 'update', api(async (id, o) => { await req('notify', { id, opts: o || {}, update: true }); return true; }));
    setProp(N, 'clear', api(async (id) => req('notifyClear', { id })));
    setProp(N, 'getAll', api(async () => req('notifyAll', {})));
    setProp(N, 'getPermissionLevel', api(async () => 'granted'));
  }

  // ───────── разрешения ─────────
  // Окна запроса разрешения в WebView2 нет: запрос молча отклоняется, а попап расширения теряет фокус и закрывается.
  // MyBrowser даёт необязательные разрешения сразу при установке, поэтому запрос просто отвечает, есть ли они.

  if (C.permissions && C.permissions.contains) {
    const P = C.permissions;
    const contains = P.contains.bind(P);
    setProp(P, 'request', api(async (p) => {
      try { return await contains(p || {}); } catch (e) { return true; }
    }));
  }

  // ───────── закладки ─────────
  // В движке у chrome.bookmarks свои, невидимые закладки. Здесь они — закладки MyBrowser (панель закладок профиля):
  // корень '0', панель закладок '1', «Другие закладки» '2' (в MyBrowser их нет — пишутся на панель).

  if (C.bookmarks) {
    const B = C.bookmarks;
    const bm = (m, ...a) => req('bm', { m, a });
    const ev = {};
    for (const name of ['onCreated', 'onRemoved', 'onChanged', 'onMoved', 'onChildrenReordered', 'onImportBegan', 'onImportEnded']) {
      ev[name] = makeEvent();
      setProp(B, name, ev[name].api);
    }
    hostEvents.bookmark = (d) => { const e = ev[d.kind]; if (e) e.fire(...(d.args || [])); };
    const ids = (x) => Array.isArray(x) ? x.map(String) : [String(x)];
    setProp(B, 'get', api(async (x) => bm('get', ids(x))));
    setProp(B, 'getChildren', api(async (id) => bm('getChildren', String(id))));
    setProp(B, 'getRecent', api(async (n) => bm('getRecent', n | 0)));
    setProp(B, 'getTree', api(async () => bm('getTree')));
    setProp(B, 'getSubTree', api(async (id) => bm('getSubTree', String(id))));
    setProp(B, 'search', api(async (q) => bm('search', typeof q === 'string' ? { query: q } : (q || {}))));
    setProp(B, 'create', api(async (o) => bm('create', o || {})));
    setProp(B, 'move', api(async (id, o) => bm('move', String(id), o || {})));
    setProp(B, 'update', api(async (id, o) => bm('update', String(id), o || {})));
    setProp(B, 'remove', api(async (id) => { await bm('remove', String(id)); }));
    setProp(B, 'removeTree', api(async (id) => { await bm('removeTree', String(id)); }));
  }

  // ───────── контекстные меню ─────────
  // В WebView2 пункты chrome.contextMenus никуда не попадают. Здесь пункты уходят в служебную страницу (она хранит
  // список расширения между запусками), MyBrowser показывает их в меню значка (contexts "action") и в меню страницы,
  // а щелчок приходит обратно событием onClicked.

  const CM = C.contextMenus || C.menus;
  const manifest = (() => { try { return C.runtime.getManifest(); } catch (e) { return {}; } })();
  const wantsMenus = !!CM || ((manifest.permissions || []).includes('contextMenus'));
  if (wantsMenus) {
    const M = CM || {};
    if (!CM) setProp(C, 'contextMenus', M);
    const clickedMenu = makeEvent();
    const onclicks = new Map(); // старый способ: create({ onclick }) — функция живёт только здесь
    let seqId = 0;
    // Служебная страница могла ещё не загрузиться (расширение только поставили) — повторяем, пока не ответит.
    async function menuReq(args, op) {
      for (let i = 0; ; i++) {
        try { return await req(op || 'menu', args, 5000); } catch (e) {
          const msg = (e && e.message) || '';
          if (i >= 40 || !/Receiving end|не ответил|Could not establish/i.test(msg)) throw e;
          await new Promise((r) => setTimeout(r, 250));
        }
      }
    }
    const plain = (p) => {
      const o = {};
      for (const k of ['id', 'parentId', 'title', 'type', 'contexts', 'checked', 'enabled', 'visible', 'documentUrlPatterns', 'targetUrlPatterns']) {
        if (p[k] !== undefined) o[k] = p[k];
      }
      return o;
    };
    // Как в Chrome: create возвращает id сразу, результат — в колбэк (ошибка — в runtime.lastError).
    function call(args, cb, value) {
      const p = menuReq(args).then(() => value);
      if (typeof cb === 'function') { p.then(() => { try { cb(); } catch (e) { console.error(e); } }, (e) => withLastError(e, cb)); return undefined; }
      return p;
    }
    setProp(M, 'create', function (props, cb) {
      props = Object.assign({}, props || {});
      const id = props.id !== undefined ? props.id : ('mb' + Date.now().toString(36) + (++seqId));
      if (typeof props.onclick === 'function') onclicks.set(String(id), props.onclick);
      const p = call({ op: 'create', item: Object.assign(plain(props), { id }) }, cb, id);
      if (p && p.catch) p.catch((e) => console.error(e));
      return id;
    });
    setProp(M, 'update', function (id, props, cb) {
      props = Object.assign({}, props || {});
      if (typeof props.onclick === 'function') onclicks.set(String(id), props.onclick);
      const upd = plain(props); delete upd.id;
      return call({ op: 'update', id, item: upd }, cb);
    });
    setProp(M, 'remove', function (id, cb) { onclicks.delete(String(id)); return call({ op: 'remove', id }, cb); });
    setProp(M, 'removeAll', function (cb) { onclicks.clear(); return call({ op: 'removeAll' }, cb); });
    setProp(M, 'onClicked', clickedMenu.api);
    if (M.ACTION_MENU_TOP_LEVEL_LIMIT === undefined) setProp(M, 'ACTION_MENU_TOP_LEVEL_LIMIT', 6);
    if (CM && C.menus && C.menus !== CM) setProp(C, 'menus', M);
    // Расширение поставили, когда MyBrowser ещё не умел меню: его onInstalled уже отработал впустую. Один раз
    // на версию повторяем onInstalled (reason «chrome_update», как при обновлении браузера), чтобы пункты создались.
    if (IS_SW && C.runtime.onInstalled) {
      const installed = [];
      const ev = C.runtime.onInstalled;
      const add = ev.addListener.bind(ev);
      setProp(ev, 'addListener', (fn, ...rest) => { if (typeof fn === 'function') installed.push(fn); return add(fn, ...rest); });
      setTimeout(() => {
        menuReq({}, 'menuInit').then((first) => {
          if (!first) return;
          for (const fn of installed) { try { fn({ reason: 'chrome_update' }); } catch (e) { console.error(e); } }
        }).catch(() => {});
      }, 0);
    }
    hostEvents.menuClick = async (d) => {
      const st = await state();
      let tab;
      try { tab = d.w != null ? fixTab(await nativeOne(d.w), st) : undefined; } catch (e) { tab = undefined; }
      const info = d.info || {};
      const own = onclicks.get(String(info.menuItemId));
      if (own) { try { own(info, tab); } catch (e) { console.error(e); } }
      clickedMenu.fire(info, tab);
    };
  }

  // ───────── события от MyBrowser ─────────

  function hostEventsHandler(msg) {
    const x = msg && msg.__mb;
    if (!x || x.t !== 'event') return;
    stateMemo = null; // событие от MyBrowser значит, что вкладки или окна уже другие: запомненное состояние устарело
    const h = hostEvents[x.kind];
    if (h) { try { h(x.data || {}); } catch (e) { console.error(e); } }
  }
  // Свой обработчик — в обход фильтра выше (он прячет __mb только от обработчиков расширения).
  rawAddMessage(hostEventsHandler);

  hostEvents.announce = () => { for (const x of sent.values()) send(x.kind, x.data); if (IS_SW) state(); };
  if (IS_SW) { report('hello', {}); state(); }
})();

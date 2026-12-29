// The native "Add to Chrome" button in the Chrome Web Store.
// The store installs extensions through the closed browser API chrome.webstorePrivate. In WebView2 this API exists on the store page,
// but installation does not work behind it. Here its installation methods (and chrome.management, by which the store learns what is installed)
// are replaced with our own: the request goes to the program (MainWindow.WebStore.cs), which asks the user and installs the extension.
// Messages: to the program "extstore|{n, op, …}", back "extstore|{n, result}" and "extstore|{event, …}".
(() => {
  if (location.hostname !== 'chromewebstore.google.com' || window.top !== window || !window.chrome || !chrome.webview) return;
  const view = chrome.webview;
  const waiting = new Map();
  const listeners = { installed: new Set(), uninstalled: new Set(), enabled: new Set(), disabled: new Set() };
  let last = 0;

  const ask = (op, data) => new Promise((resolve) => {
    const n = ++last;
    waiting.set(n, resolve);
    view.postMessage('extstore|' + JSON.stringify({ n, op, ...data }));
  });

  view.addEventListener('message', (e) => {
    if (typeof e.data !== 'string' || !e.data.startsWith('extstore|')) return;
    const m = JSON.parse(e.data.slice(9));
    if (m.event) {
      for (const f of [...(listeners[m.event] || [])]) try { f(m.data); } catch (err) { console.error(err); }
      return;
    }
    const resolve = waiting.get(m.n);
    waiting.delete(m.n);
    if (resolve) resolve(m.result);
  });

  // chrome.* methods take a function as the last argument, and return a Promise without it.
  const method = (run) => (...args) => {
    const callback = typeof args[args.length - 1] === 'function' ? args.pop() : null;
    const promise = Promise.resolve(run(...args));
    if (!callback) return promise;
    promise.then((r) => callback(r));
  };
  const event = (kind) => ({
    addListener: (f) => { listeners[kind].add(f); },
    removeListener: (f) => { listeners[kind].delete(f); },
    hasListener: (f) => listeners[kind].has(f),
    hasListeners: () => listeners[kind].size > 0,
  });
  // The rest (enumerations, account sign-in, WebGL…) is left to the engine.
  const replace = (name, own) => {
    const value = Object.assign({}, chrome[name], own);
    try { Object.defineProperty(chrome, name, { value, writable: true, enumerable: true, configurable: true }); }
    catch (err) { console.error('MyBrowser: chrome.' + name, err); }
  };

  replace('webstorePrivate', {
    getExtensionStatus: method((id) => ask('status', { id })),
    beginInstallWithManifest3: method((d) => ask('begin', { id: d.id, name: d.localizedName || '', manifest: d.manifest || '' })),
    completeInstall: method((id) => ask('complete', { id })),
  });
  replace('management', {
    getAll: method(() => ask('all')),
    get: method((id) => ask('all').then((all) => all.find((x) => x.id === id))),
    setEnabled: method((id, on) => ask('enable', { id, on: !!on })),
    uninstall: method((id) => ask('uninstall', { id })),
    onInstalled: event('installed'),
    onUninstalled: event('uninstalled'),
    onEnabled: event('enabled'),
    onDisabled: event('disabled'),
  });
})();

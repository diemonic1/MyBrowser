// MyBrowser: media keys for extensions. An extension script lives in its own world: the browser's media bar (MediaControls.cs, page world)
// does not see its navigator.mediaSession.setActionHandler. We tell it that a handler exists and call it at its request.
(() => {
  if (self.__mbMediaHook) return;
  self.__mbMediaHook = true;
  try {
    const ms = navigator.mediaSession;
    const set = ms.setActionHandler.bind(ms);
    const id = Math.random().toString(36).slice(2);
    const handlers = {};
    ms.setActionHandler = (action, handler) => {
      set(action, handler);
      handlers[action] = handler;
      document.dispatchEvent(new CustomEvent('mb-media-set', { detail: id + '|' + action + '|' + (typeof handler === 'function' ? 1 : 0) }));
    };
    document.addEventListener('mb-media-run', (e) => {
      const [to, action] = String(e.detail).split('|');
      if (to === id && typeof handlers[action] === 'function') handlers[action]({ action });
    });
  } catch (e) { /* no media session */ }
})();

namespace MyBrowser.Next;

/// <summary>
/// Скрипт приложений (как NotifyScript WPF-версии). Notification API страницы подменяется своим: разрешение всегда есть, а
/// каждое уведомление уходит браузеру (вместе с аватаркой, переведённой в data:-адрес — у Telegram это blob-ссылки, снаружи
/// страницы их не прочитать). Щелчок по нашему уведомлению возвращается странице как click. Уведомления через service worker
/// (registration.showNotification) тоже идут сюда.
/// </summary>
public static class NotifyScripts
{
    public const string Notify = """
        (function () {
          if (window.top !== window || window.__myBrowserNotify) return;
          window.__myBrowserNotify = true;
          var seq = 0, live = {};
          function post(m) { try { window.chrome.webview.postMessage(m); } catch (e) {} }
          function toData(url, cb) {
            if (!url) return cb('');
            if (/^data:/.test(url)) return cb(url);
            try {
              fetch(url).then(function (r) { return r.blob(); }).then(function (b) {
                if (!b || b.size > 400000) return cb('');
                var fr = new FileReader();
                fr.onload = function () { cb(String(fr.result || '')); };
                fr.onerror = function () { cb(''); };
                fr.readAsDataURL(b);
              }).catch(function () { cb(''); });
            } catch (e) { cb(''); }
          }
          function Note(title, options) {
            options = options || {};
            var self = this, id = ++seq;
            this.title = String(title == null ? '' : title);
            this.body = String(options.body || '');
            this.icon = options.icon || options.image || '';
            this.tag = options.tag || '';
            this.data = options.data;
            this.silent = !!options.silent;
            this.onclick = this.onclose = this.onshow = this.onerror = null;
            this._l = {};
            this._id = id;
            live[id] = this;
            toData(this.icon, function (icon) {
              post('notify|' + JSON.stringify({ id: id, title: self.title, body: self.body, icon: icon }));
            });
            setTimeout(function () { self._fire('show'); }, 0);
          }
          Note.prototype.addEventListener = function (t, f) { (this._l[t] = this._l[t] || []).push(f); };
          Note.prototype.removeEventListener = function (t, f) {
            var a = this._l[t]; if (!a) return; var i = a.indexOf(f); if (i >= 0) a.splice(i, 1);
          };
          Note.prototype.dispatchEvent = function (ev) { this._fire(ev && ev.type); return true; };
          Note.prototype._fire = function (t) {
            var self = this, ev = { type: t, target: this, currentTarget: this, preventDefault: function () {} };
            try { if (typeof this['on' + t] === 'function') this['on' + t](ev); } catch (e) {}
            (this._l[t] || []).slice().forEach(function (f) { try { f.call(self, ev); } catch (e) {} });
          };
          Note.prototype.close = function () {
            if (!live[this._id]) return;
            delete live[this._id];
            this._fire('close');
          };
          Note.permission = 'granted';
          Note.maxActions = 0;
          Note.requestPermission = function (cb) { if (typeof cb === 'function') cb('granted'); return Promise.resolve('granted'); };
          try { window.Notification = Note; } catch (e) {}
          try {
            if (navigator.permissions && navigator.permissions.query) {
              var q = navigator.permissions.query.bind(navigator.permissions);
              navigator.permissions.query = function (d) {
                if (d && d.name === 'notifications')
                  return Promise.resolve({ state: 'granted', status: 'granted', onchange: null,
                    addEventListener: function () {}, removeEventListener: function () {} });
                return q(d);
              };
            }
          } catch (e) {}
          try {
            if (window.ServiceWorkerRegistration) {
              ServiceWorkerRegistration.prototype.showNotification = function (title, options) {
                var n = new Note(title, options);
                n.onclick = function () { try { window.focus(); } catch (e) {} };
                return Promise.resolve();
              };
              ServiceWorkerRegistration.prototype.getNotifications = function () { return Promise.resolve([]); };
            }
          } catch (e) {}
          // Push в WebView2 не работает, а сайты, видя PushManager, отдают уведомление своему service worker
          // (так делает Telegram) — оно туда уходит и пропадает. Без PushManager они создают Notification на странице.
          try { delete window.PushManager; } catch (e) {}
          try { window.PushManager = undefined; } catch (e) {}
          // Запасной путь для Telegram: перехватываем его сообщение service worker'у «покажи уведомление».
          try {
            if (window.ServiceWorker && ServiceWorker.prototype.postMessage) {
              var swPost = ServiceWorker.prototype.postMessage;
              ServiceWorker.prototype.postMessage = function (msg) {
                if (msg && msg.type === 'showMessageNotification' && msg.payload) {
                  var p = msg.payload;
                  var n = new Note(p.title, { body: p.body, icon: p.icon, tag: p.tag });
                  n.onclick = function () {
                    try {
                      navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'focusMessage',
                        payload: { chatId: p.chatId, messageId: p.messageId, threadId: p.threadId } } }));
                    } catch (e) {}
                  };
                  return;
                }
                return swPost.apply(this, arguments);
              };
            }
          } catch (e) {}
          window.chrome.webview.addEventListener('message', function (e) {
            var m = String(e.data || '');
            if (m.indexOf('notifyclick|') === 0) {
              var n = live[parseInt(m.slice(12), 10)];
              if (n) { try { window.focus(); } catch (x) {} n._fire('click'); }
            }
          });
        })();
        """;
}

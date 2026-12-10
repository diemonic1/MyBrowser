// Страница загрузилась: если своей рабочей иконки у неё нет, просим фоновый скрипт найти иконку основного домена
// и подключаем её как <link rel="icon"> (картинкой data:, чтобы не зависеть от правил безопасности страницы).
(function () {
  if (window.top !== window) return;

  // Основной домен: последние две части имени, три — для co.uk, com.ru и т. п. (как в MyBrowser, SiteKey).
  function siteKey(host) {
    host = host.toLowerCase();
    if (/^[\d.]+$/.test(host) || host.indexOf(':') >= 0 || host.indexOf('.') < 0) return null;
    var parts = host.split('.');
    if (parts.length <= 2) return host;
    var second = parts[parts.length - 2];
    var take = parts[parts.length - 1].length === 2 &&
      ['co', 'com', 'org', 'net', 'gov', 'edu', 'ac', 'msk', 'spb'].indexOf(second) >= 0 ? 3 : 2;
    return parts.slice(-Math.min(take, parts.length)).join('.');
  }

  function check() {
    var key = siteKey(location.hostname);
    if (!key) return;
    var own = Array.prototype.map.call(document.querySelectorAll('link[rel~="icon" i]'), function (l) { return l.href; });
    if (own.length === 0) own = [location.origin + '/favicon.ico'];
    var candidates = ['https://' + key + '/favicon.ico', 'https://www.' + key + '/favicon.ico']
      .filter(function (u) { return u.indexOf(location.origin + '/') !== 0; });
    if (candidates.length === 0) return;

    chrome.runtime.sendMessage({ own: own, candidates: candidates }, function (reply) {
      if (chrome.runtime.lastError || !reply || !reply.icon) return;
      // Нерабочие объявленные иконки убираем, чтобы браузер взял нашу.
      document.querySelectorAll('link[rel~="icon" i]').forEach(function (l) { l.remove(); });
      var link = document.createElement('link');
      link.rel = 'icon';
      link.href = reply.icon;
      (document.head || document.documentElement).appendChild(link);
    });
  }

  // Одностраничные сайты добавляют иконку скриптом чуть позже — даём им время.
  setTimeout(check, 800);
})();

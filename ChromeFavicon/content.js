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

  function attach(href) {
    // Нерабочие объявленные иконки убираем, чтобы браузер взял нашу.
    document.querySelectorAll('link[rel~="icon" i]').forEach(function (l) { l.remove(); });
    var link = document.createElement('link');
    link.rel = 'icon';
    link.href = href;
    (document.head || document.documentElement).appendChild(link);
  }

  // Первая картинка на странице, похожая на логотип: видимая, почти квадратная, 12–256 px.
  function pageLogo() {
    var els = document.querySelectorAll('svg, img');
    for (var n = 0; n < els.length; n++) {
      var el = els[n], r = el.getBoundingClientRect();
      if (r.width < 12 || r.height < 12 || r.width > 256 || r.height > 256) continue;
      var k = r.width / r.height;
      if (k < 0.6 || k > 1.7) continue;
      var src;
      if (el.tagName.toLowerCase() === 'svg') {
        var c = el.cloneNode(true);
        c.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
        if (!c.getAttribute('viewBox')) c.setAttribute('viewBox', '0 0 ' + r.width + ' ' + r.height);
        c.setAttribute('width', '64'); c.setAttribute('height', '64');
        c.style.color = getComputedStyle(el).color;
        src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(new XMLSerializer().serializeToString(c));
      } else {
        if (!el.complete || !el.naturalWidth) continue;
        src = el.currentSrc || el.src;
      }
      var img = new Image();
      img.onload = function () {
        try {
          var cv = document.createElement('canvas'); cv.width = cv.height = 64;
          cv.getContext('2d').drawImage(img, 0, 0, 64, 64);
          attach(cv.toDataURL('image/png'));
        } catch (e) { attach(src); }
      };
      img.src = src;
      return;
    }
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
      if (chrome.runtime.lastError || !reply || reply.own) return;
      if (reply.icon) attach(reply.icon);
      else pageLogo(); // ни своей, ни у основного домена — логотип со страницы, как в Яндексе
    });
  }

  // Одностраничные сайты добавляют иконку скриптом чуть позже — даём им время.
  setTimeout(check, 800);
})();

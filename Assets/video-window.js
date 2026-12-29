// Видео в отдельном окне (VideoWindow.cs). Скрипт стоит в каждом документе, в том числе во вложенных кадрах: при наведении на видео
// показывает кнопку в его правом верхнем углу. По нажатию открывает пустое окно (программа узнаёт его по имени) и рисует в нём
// живую картинку видео и элементы управления. Само видео остаётся в плеере сайта, на его месте — заглушка с кнопкой возврата.
// Почему не перенос самого <video> — docs/ARCHITECTURE.md, п. 57.
// texts — тексты video_window.* из Locales/<язык>.json, их передаёт VideoWindow.cs.
(function (token, texts) {
  if (window.__mbVideo) return;
  window.__mbVideo = 1;
  function T(key) { return texts[key] || key; }
  var openWindow = window.open;
  var MIN_W = 200, MIN_H = 110;
  var cur = null;          // видео, вынесенное из этого документа
  var btnHost = null, btn = null, target = null, hideTimer = 0, lastMove = 0;

  // ───────────── мелочи ─────────────

  function make(doc, tag, cls, parent) {
    var e = doc.createElement(tag);
    if (cls) e.className = cls;
    if (parent) parent.appendChild(e);
    return e;
  }
  function icon(doc, paths, fill) {
    var ns = 'http://www.w3.org/2000/svg', s = doc.createElementNS(ns, 'svg');
    s.setAttribute('viewBox', '0 0 24 24');
    paths.forEach(function (d) {
      var p = doc.createElementNS(ns, 'path');
      p.setAttribute('d', d);
      s.appendChild(p);
    });
    if (fill) s.setAttribute('class', 'fill');
    return s;
  }
  function setIcon(b, paths, fill) { b.replaceChildren(icon(b.ownerDocument, paths, fill)); }
  function style(root, win, css) {
    var sheet = new win.CSSStyleSheet();
    sheet.replaceSync(css);
    root.adoptedStyleSheets = [sheet];
  }
  var POP = ['M4 5h16v6', 'M4 5v14h7', 'M14 14h7v5h-7z'];
  var SVG = 'svg{width:20px;height:20px;fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round;pointer-events:none}svg.fill{fill:currentColor}';

  // ───────────── кнопка над видео ─────────────

  function under(x, y) {
    var root = document, all = [];
    for (;;) {
      var list = root.elementsFromPoint(x, y);
      all = all.concat(list);
      var top = list[0];
      if (!top || !top.shadowRoot || top.shadowRoot === root) return all;
      root = top.shadowRoot;
    }
  }
  function contains(r, x, y) { return x >= r.left && x < r.right && y >= r.top && y < r.bottom; }
  function fits(v) {
    if (!v.videoWidth || (cur && cur.video === v)) return false;
    var r = v.getBoundingClientRect();
    return r.width >= MIN_W && r.height >= MIN_H;
  }
  /** Видео под курсором. Сверху обычно лежат кнопки плеера, а само видео бывает «прозрачным» для мыши — тогда узнаём по общей обёртке. */
  function find(x, y) {
    var all = under(x, y);
    var direct = all.find(function (e) { return e.localName === 'video' && fits(e); });
    if (direct) return direct;
    var top = all[0], videos = document.getElementsByTagName('video');
    for (var i = 0; top && i < videos.length; i++) {
      var v = videos[i], r = v.getBoundingClientRect();
      if (!contains(r, x, y) || !fits(v) || !v.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
      for (var a = v.parentElement, n = 0; a && n < 6; a = a.parentElement, n++) {
        var ar = a.getBoundingClientRect();
        if (ar.width * ar.height > r.width * r.height * 1.3) break;
        if (a.contains(top)) return v;
      }
    }
    return null;
  }

  function hideButton() {
    clearTimeout(hideTimer);
    target = null;
    if (btn) btn.classList.remove('on');
    if (btnHost) btnHost.style.pointerEvents = 'none';
  }
  function showButton(v) {
    if (!btnHost) {
      btnHost = document.createElement('mybrowser-video');
      btnHost.style.cssText = 'all:initial;position:fixed;z-index:2147483647;left:0;top:0;width:34px;height:34px;pointer-events:none;';
      var root = btnHost.attachShadow({ mode: 'closed' });
      style(root, window, 'button{all:unset;box-sizing:border-box;width:34px;height:34px;display:flex;align-items:center;justify-content:center;'
        + 'border-radius:8px;cursor:pointer;color:#fff;background:rgba(20,20,24,.72);opacity:0;transition:opacity .12s ease-out,background .1s}'
        + 'button.on{opacity:1}button:hover{background:rgba(20,20,24,.95)}' + SVG);
      btn = make(document, 'button', '', root);
      btn.title = T('video_window.open_tip');
      setIcon(btn, POP);
    }
    if (!btnHost.isConnected) document.documentElement.appendChild(btnHost);
    var r = v.getBoundingClientRect();
    btnHost.style.left = Math.round(Math.min(r.right, document.documentElement.clientWidth || innerWidth) - 44) + 'px';
    btnHost.style.top = Math.round(Math.max(r.top, 0) + 10) + 'px';
    btnHost.style.pointerEvents = 'auto';
    target = v;
    btn.classList.add('on');
    clearTimeout(hideTimer);
    hideTimer = setTimeout(hideButton, 2500);
  }

  window.addEventListener('pointermove', function (e) {
    if (e.buttons || e.timeStamp - lastMove < 80) return;
    lastMove = e.timeStamp;
    if (document.fullscreenElement) { hideButton(); return; }
    if (target && e.composedPath().indexOf(btnHost) >= 0) { showButton(target); return; }
    var v = find(e.clientX, e.clientY);
    if (v) showButton(v); else if (target) hideButton();
  }, { capture: true, passive: true });
  document.addEventListener('mouseleave', hideButton);
  window.addEventListener('scroll', function () { if (target) hideButton(); }, { capture: true, passive: true });

  // Нажатия на наши кнопки до страницы не доходят: иначе плеер ставил бы видео на паузу. Кнопку заглушки узнаём и по месту:
  // поверх неё может лежать прозрачный слой плеера.
  function hit(e) {
    var path = e.composedPath();
    if (btnHost && path.indexOf(btnHost) >= 0) return 'out';
    if (cur && cur.cover && contains(cur.coverButton.getBoundingClientRect(), e.clientX, e.clientY)
      && under(e.clientX, e.clientY).indexOf(cur.cover) >= 0) return 'in';
    return cur && cur.cover && path.indexOf(cur.cover) >= 0 ? 'cover' : null;
  }
  ['pointerdown', 'pointerup', 'mousedown', 'mouseup', 'click', 'dblclick'].forEach(function (type) {
    window.addEventListener(type, function (e) {
      var what = e.isTrusted ? hit(e) : null;
      if (!what || e.button !== 0) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      if (type !== 'click') return;
      if (what === 'out' && target) { var v = target; hideButton(); popOut(v); }
      else if (what === 'in') cur.close();
    }, true);
  });

  // ───────────── вынос ─────────────

  /** Своё окно не вышло (защита от копирования, запрет окон у кадра) — окошко самого движка. */
  function enginePicture(v) {
    try {
      v.disablePictureInPicture = false;
      v.requestPictureInPicture().catch(function () {});
    } catch (e) {}
  }

  /** Что пошло не так — в журнал программы (VideoWindow.Attach): снаружи видно только пустое окно. Адресов в журнале быть не должно (инкогнито). */
  function report(what, e) {
    try { window.chrome.webview.postMessage('mbvideo-log|' + (what + (e ? ': ' + (e.stack || e) : '')).replace(/https?:[^\s"')]+/g, '…')); } catch (x) {}
  }
  function state(v, w) {
    var t = 'видео ' + v.videoWidth + 'x' + v.videoHeight + ' готово ' + v.readyState + (v.paused ? ' пауза' : '') + ', окно ';
    try { return t + (!w ? 'нет' : w.closed ? 'закрыто' : w.location.href + ' ' + w.document.readyState + ' элементов ' + (w.document.body ? w.document.body.children.length : 'нет body')); }
    catch (e) { return t + 'недоступно: ' + e; }
  }

  function popOut(v) {
    if (cur) cur.close();
    if (v.mediaKeys) { enginePicture(v); return; } // защищённое видео на canvas рисуется чёрным
    var ratio = v.videoWidth / v.videoHeight, area = 480 * 270;
    var width = Math.round(Math.sqrt(area * ratio)), height = Math.round(width / ratio), w = null;
    try { w = openWindow.call(window, 'about:blank', 'mbvideo-' + token + '-' + Date.now(), 'popup,width=' + width + ',height=' + height); } catch (e) {}
    var why = null;
    try { if (!w) why = 'window.open вернул null'; else if (!w.document.body) why = 'в окне нет body'; } catch (e) { why = 'нет доступа к окну: ' + e; }
    if (why) {
      report('Видео не вынесено, ' + why + '; ' + state(v, w));
      try { if (w) w.close(); } catch (e) {}
      enginePicture(v);
      return;
    }
    fill(v, w, 0);
  }

  /** Рисует окно. Страницу в нём успели подменить (документ другой) — ещё раз, уже в новой. */
  function fill(v, w, again) {
    try {
      cur = session(v, w, function () {
        report('Страницу в окне с видео подменили (' + again + '); ' + state(v, w));
        if (again < 3) fill(v, w, again + 1);
      });
    } catch (e) {
      report('Видео не вынесено; ' + state(v, w), e);
      if (cur) cur.close();
      cur = null;
      try { w.close(); } catch (x) {}
    }
  }

  function session(v, w, replaced) {
    var s = cur = { video: v, cover: null, coverButton: null, close: close }; // сразу: сорвётся на полпути — будет что закрыть
    var d = w.document, done = false, off = [];
    function on(t, types, f, o) {
      types.split(' ').forEach(function (type) {
        t.addEventListener(type, f, o);
        off.push(function () { t.removeEventListener(type, f, o); });
      });
    }
    // Связь с программой появляется в новом окне не сразу: сообщения до этого ждут в очереди.
    var queue = [], linked = false;
    function post(m) {
      queue.push(m);
      try { if (w.chrome && w.chrome.webview) while (queue.length) w.chrome.webview.postMessage('mbvid|' + queue.shift()); } catch (e) {}
    }
    function link(tries) {
      if (done || linked) return;
      if (!w.chrome || !w.chrome.webview) { if (tries < 100) w.setTimeout(function () { link(tries + 1); }, 50); return; }
      linked = true;
      w.chrome.webview.addEventListener('message', receive);
      post('ready');
    }

    // ── разметка окна ──
    d.title = document.title;
    style(d, w, 'html,body{margin:0;height:100%;background:#000;overflow:hidden;user-select:none;font:13px "Segoe UI",sans-serif;color:#fff}'
      + 'canvas{position:fixed;inset:0;width:100%;height:100%;object-fit:contain}'
      + '.ui{position:fixed;inset:0;opacity:0;transition:opacity .12s ease-out;cursor:none}.ui.on{opacity:1;cursor:default}'
      + '.ui:not(.on) .top,.ui:not(.on) .bottom{pointer-events:none}'
      + '.top{position:absolute;left:0;right:0;top:0;height:64px;box-sizing:border-box;padding:5px 5px 0 14px;display:flex;align-items:flex-start;background:linear-gradient(rgba(0,0,0,.7),transparent)}'
      + '.title{flex:1;min-width:0;line-height:32px;font-size:15px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;text-shadow:0 1px 3px #000}'
      + '.bottom{position:absolute;left:0;right:0;bottom:0;height:88px;box-sizing:border-box;padding:30px 8px 4px;background:linear-gradient(transparent,rgba(0,0,0,.75))}'
      + '.line{position:relative;height:16px;margin:0 6px;cursor:pointer;touch-action:none}'
      + '.line i{position:absolute;left:0;top:6px;height:4px;border-radius:2px;background:rgba(255,255,255,.35);width:100%;transition:height .08s,top .08s}'
      + '.line:hover i{height:6px;top:5px}.line i.buf{width:0;background:rgba(255,255,255,.35)}.line i.pos{width:0;background:#fff}'
      + '.line b{position:absolute;top:2px;width:12px;height:12px;margin-left:-6px;border-radius:50%;background:#fff;opacity:0;transition:opacity .08s}.line:hover b{opacity:1}'
      + '.tip{position:absolute;bottom:20px;transform:translateX(-50%);padding:2px 6px;border-radius:5px;background:rgba(20,20,24,.9);font-size:12px;display:none}.line:hover .tip{display:block}'
      + '.row{display:flex;align-items:center;height:36px;position:relative}.gap{flex:1}'
      + '.time{position:absolute;left:50%;transform:translateX(-50%);font-size:14px;font-variant-numeric:tabular-nums;white-space:nowrap;text-shadow:0 1px 3px #000}'
      + 'button{all:unset;box-sizing:border-box;flex:none;width:34px;height:32px;display:flex;align-items:center;justify-content:center;border-radius:7px;cursor:pointer;transition:background .08s}'
      + 'button:hover{background:rgba(255,255,255,.2)}button:active{background:rgba(255,255,255,.3)}'
      + '.vol{width:0;overflow:hidden;transition:width .12s ease-out;height:20px;position:relative;cursor:pointer;touch-action:none}.sound{display:flex;align-items:center}'
      + '.sound:hover .vol,.vol.drag{width:64px}.vol i{position:absolute;left:4px;top:8px;height:4px;width:54px;border-radius:2px;background:rgba(255,255,255,.35)}.vol i.pos{background:#fff}'
      + '.menu{position:absolute;right:8px;bottom:44px;padding:6px;border-radius:10px;background:#1f1f23;border:1px solid #3a3a40;display:none;box-shadow:0 4px 16px rgba(0,0,0,.45)}.menu.on{display:block}'
      + '.menu div{padding:3px 8px 5px;color:#a0a0a8;font-size:12px}.speeds{display:flex}.speeds button{width:auto;padding:0 7px;height:28px;font-size:12px}'
      + '.menu button.sel{background:#55555e;color:#fff}.menu .loop{width:100%;height:28px;padding:0 8px;justify-content:flex-start;margin-top:4px}'
      + '.more svg{stroke-width:3.5}'
      + '.edge{position:fixed;z-index:5}:fullscreen .edge{display:none}'
      + '@media(max-width:350px){.time{font-size:12px}.sound:hover .vol{width:0}}@media(max-width:270px){.time{display:none}}'
      + '@media(max-height:170px){.bottom{height:62px;padding-top:4px}.top{height:40px}}' + SVG);
    var body = d.body;
    var pic = make(d, 'canvas', '', body), pen = pic.getContext('2d', { alpha: false });
    var ui = make(d, 'div', 'ui on', body);
    var top = make(d, 'div', 'top', ui), title = make(d, 'div', 'title', top);
    function button(parent, tip, paths, click, cls, fill) {
      var b = make(d, 'button', cls || '', parent);
      b.title = tip;
      setIcon(b, paths, fill);
      b.addEventListener('click', click);
      return b;
    }
    button(top, T('video_window.to_tab_tip'), ['M20 13V4H4v16h7', 'M20 20l-7-7', 'M13 18v-5h5'], back);
    button(top, T('video_window.return_tip'), ['M5 5l14 14', 'M19 5L5 19'], function () { close(); });
    var bottom = make(d, 'div', 'bottom', ui);
    var line = make(d, 'div', 'line', bottom);
    make(d, 'i', '', line);
    var buf = make(d, 'i', 'buf', line), pos = make(d, 'i', 'pos', line), knob = make(d, 'b', '', line), tip = make(d, 'span', 'tip', line);
    var row = make(d, 'div', 'row', bottom);
    var play = button(row, '', [], toggle);
    var sound = make(d, 'div', 'sound', row), mute = button(sound, '', [], function () { v.muted = !v.muted; });
    var vol = make(d, 'div', 'vol', sound);
    make(d, 'i', '', vol);
    var volPos = make(d, 'i', 'pos', vol);
    make(d, 'div', 'gap', row);
    var time = make(d, 'div', 'time', row);
    button(row, T('video_window.more_tip'), ['M12 5h.01', 'M12 12h.01', 'M12 19h.01'], function () { menu.classList.toggle('on'); paint(); }, 'more');
    var full = button(row, T('video_window.full_screen_tip'), [], fullScreen);
    var menu = make(d, 'div', 'menu', ui);
    make(d, 'div', '', menu).textContent = T('video_window.speed');
    var speeds = make(d, 'div', 'speeds', menu);
    [0.5, 0.75, 1, 1.25, 1.5, 2].forEach(function (k) {
      var b = make(d, 'button', '', speeds);
      b.textContent = String(k).replace('.', ',');
      b.rate = k;
      b.addEventListener('click', function () { v.playbackRate = k; });
    });
    var loop = make(d, 'button', 'loop', menu);
    loop.textContent = T('video_window.loop');
    loop.addEventListener('click', function () { v.loop = !v.loop; paint(); });
    // Края окна: за них тянут размер (соотношение сторон держит программа).
    [['top', 'left:0;right:0;top:0;height:4px;cursor:ns-resize'], ['bottom', 'left:0;right:0;bottom:0;height:4px;cursor:ns-resize'],
     ['left', 'left:0;top:0;bottom:0;width:5px;cursor:ew-resize'], ['right', 'right:0;top:0;bottom:0;width:5px;cursor:ew-resize'],
     ['topleft', 'left:0;top:0;width:12px;height:12px;cursor:nwse-resize'], ['topright', 'right:0;top:0;width:7px;height:7px;cursor:nesw-resize'],
     ['bottomleft', 'left:0;bottom:0;width:12px;height:12px;cursor:nesw-resize'], ['bottomright', 'right:0;bottom:0;width:12px;height:12px;cursor:nwse-resize']]
      .forEach(function (z) {
        var e = make(d, 'div', 'edge', body);
        e.style.cssText = z[1];
        e.addEventListener('pointerdown', function (ev) { if (ev.button === 0) { ev.preventDefault(); post('size|' + z[0]); } });
      });

    // ── картинка ──
    // Кадры рисуем сами на каждое обновление экрана. Не пропускать «лишние» по счётчику кадров: пока вкладка спрятана, движок
    // меняет кадр только тогда, когда его берут (docs/ARCHITECTURE.md, п. 57).
    var fresh = 0; // на паузе рисуем только после событий, но не один раз: новый кадр бывает готов чуть позже события
    function refresh() { fresh = 30; }
    var drawn = 0;
    function draw(now) {
      if (done) return;
      w.requestAnimationFrame(draw);
      // Кадр спрятанной вкладки движок меняет не чаще 60 раз в секунду: на мониторе 60 Гц взять чуть раньше срока — пропустить его.
      if (document.hidden && now - drawn > 10) w.setTimeout(frame, 8);
      drawn = now;
      frame();
    }
    function frame() {
      if (done || v.readyState < 2 || !v.videoWidth || !w.innerWidth) return; // между роликами остаётся прежний кадр
      if (v.paused && fresh-- <= 0) return;
      var k = Math.min(1, w.devicePixelRatio * Math.min(w.innerWidth / v.videoWidth, w.innerHeight / v.videoHeight));
      var a = Math.max(1, Math.round(v.videoWidth * k)), b = Math.max(1, Math.round(v.videoHeight * k));
      if (pic.width !== a || pic.height !== b) { pic.width = a; pic.height = b; pen.imageSmoothingQuality = 'medium'; }
      try { pen.drawImage(v, 0, 0, a, b); } catch (e) {}
    }
    on(v, 'pause seeked loadeddata resize', refresh);
    w.addEventListener('resize', refresh);
    refresh();
    draw(0);
    var ratio = '';
    function sendRatio() {
      var a = v.videoWidth, b = v.videoHeight;
      if (a && b && ratio !== a + '|' + b) post('ratio|' + (ratio = a + '|' + b));
    }
    on(v, 'resize loadedmetadata', sendRatio);

    // ── управление ──
    function toggle() { if (v.paused) v.play().catch(function () {}); else v.pause(); }
    function fullScreen() { if (d.fullscreenElement) d.exitFullscreen(); else d.documentElement.requestFullscreen().catch(function () {}); }
    function clock(t) {
      t = Math.max(0, Math.floor(t || 0));
      var h = Math.floor(t / 3600), mm = Math.floor(t / 60) % 60, ss = ('0' + t % 60).slice(-2);
      return h ? h + ':' + ('0' + mm).slice(-2) + ':' + ss : mm + ':' + ss;
    }
    function known() { return isFinite(v.duration) && v.duration > 0; }
    var drag = null, shownPlay = null, shownVol = null, shownFull = null;
    function paint() {
      if (done) return;
      var t = drag != null ? drag : v.currentTime, len = v.duration;
      line.style.visibility = known() ? '' : 'hidden';
      time.textContent = known() ? clock(t) + ' / ' + clock(len) : v.srcObject || len === Infinity ? T('video_window.live') : clock(t);
      if (known()) {
        var p = Math.min(100, t / len * 100) + '%', b = 0;
        for (var i = 0; i < v.buffered.length; i++) if (v.buffered.start(i) <= t + 1) b = Math.max(b, v.buffered.end(i));
        pos.style.width = knob.style.left = p;
        buf.style.width = Math.min(100, b / len * 100) + '%';
      }
      if (shownPlay !== v.paused) {
        shownPlay = v.paused;
        setIcon(play, v.paused ? ['M7 4l13 8-13 8z'] : ['M7 5h2v14H7z', 'M15 5h2v14h-2z'], true);
        play.title = v.paused ? T('video_window.play_tip') : T('video_window.pause_tip');
      }
      var level = v.muted ? 0 : v.volume, kind = level === 0 ? 0 : level < .5 ? 1 : 2;
      if (shownVol !== kind) {
        shownVol = kind;
        var base = ['M4 9v6h4l5 4V5L8 9z'];
        setIcon(mute, kind === 0 ? base.concat('M17 10l4 4', 'M21 10l-4 4') : kind === 1 ? base.concat('M16.5 9.5a4 4 0 0 1 0 5') : base.concat('M16.5 9.5a4 4 0 0 1 0 5', 'M19 7a8 8 0 0 1 0 10'));
        mute.title = kind === 0 ? T('video_window.unmute_tip') : T('video_window.mute_tip');
      }
      volPos.style.width = level * 54 + 'px';
      var f = !!d.fullscreenElement;
      if (shownFull !== f) {
        shownFull = f;
        setIcon(full, f ? ['M9 4v5H4', 'M15 4v5h5', 'M9 20v-5H4', 'M15 20v-5h5'] : ['M4 9V4h5', 'M20 9V4h-5', 'M4 15v5h5', 'M20 15v5h-5']);
        full.title = f ? T('video_window.exit_full_screen_tip') : T('video_window.full_screen_tip');
      }
      Array.prototype.forEach.call(speeds.children, function (b) { b.classList.toggle('sel', b.rate === v.playbackRate); });
      loop.classList.toggle('sel', v.loop);
    }
    on(v, 'timeupdate play pause volumechange ratechange durationchange seeked progress ended', paint);
    d.addEventListener('fullscreenchange', paint);

    var idle = 0, over = true;
    function wake() {
      ui.classList.add('on');
      w.clearTimeout(idle);
      idle = w.setTimeout(sleep, 2500);
    }
    function sleep() {
      if (v.paused && over || drag != null || menu.classList.contains('on') && over) return;
      menu.classList.remove('on');
      ui.classList.remove('on');
    }
    d.addEventListener('pointermove', function () { over = true; wake(); });
    d.documentElement.addEventListener('mouseleave', function () { over = false; w.clearTimeout(idle); idle = w.setTimeout(sleep, 250); });
    wake();

    /** Полоса, по которой водят мышью: доля от 0 до 1. */
    function slide(el, inset, move, end) {
      function part(e) { var r = el.getBoundingClientRect(); return Math.min(1, Math.max(0, (e.clientX - r.left - inset) / (r.width - inset * 2))); }
      var held = false;
      el.addEventListener('pointerdown', function (e) {
        if (e.button !== 0) return;
        held = true;
        el.setPointerCapture(e.pointerId);
        el.classList.add('drag');
        move(part(e));
      });
      el.addEventListener('pointermove', function (e) { if (held) move(part(e)); });
      ['pointerup', 'pointercancel'].forEach(function (t) {
        el.addEventListener(t, function (e) {
          if (!held) return;
          held = false;
          el.classList.remove('drag');
          if (end) end(part(e));
        });
      });
    }
    var sought = 0;
    slide(line, 0, function (p) {
      if (!known()) return;
      drag = p * v.duration;
      if (w.performance.now() - sought > 200) { sought = w.performance.now(); v.currentTime = drag; }
      paint();
    }, function (p) { if (known()) v.currentTime = p * v.duration; drag = null; paint(); wake(); });
    line.addEventListener('pointermove', function (e) {
      var r = line.getBoundingClientRect(), p = Math.min(1, Math.max(0, (e.clientX - r.left) / r.width));
      tip.textContent = clock(p * v.duration);
      tip.style.left = Math.min(r.width - 18, Math.max(18, p * r.width)) + 'px';
    });
    slide(vol, 4, function (p) { v.volume = p; v.muted = p === 0; });

    // Свободное место: щелчок — пауза, двойной — весь экран, потянули — окно едет за мышью (двигает программа).
    var press = null, dragged = false;
    ui.addEventListener('pointerdown', function (e) {
      dragged = false;
      press = e.button === 0 && !e.target.closest('button,.line,.vol,.menu') ? [e.screenX, e.screenY] : null;
    });
    ui.addEventListener('pointermove', function (e) {
      if (!press || !(e.buttons & 1) || d.fullscreenElement) return;
      if (Math.abs(e.screenX - press[0]) + Math.abs(e.screenY - press[1]) < 5) return;
      press = null;
      dragged = true;
      post('move');
    });
    function free(e) { return !dragged && !e.target.closest('button,.line,.vol,.menu'); }
    ui.addEventListener('click', function (e) {
      if (!free(e)) return;
      if (menu.classList.contains('on')) { menu.classList.remove('on'); return; }
      toggle();
    });
    ui.addEventListener('dblclick', function (e) { if (free(e)) fullScreen(); });
    d.addEventListener('keydown', function (e) {
      if (e.ctrlKey || e.altKey || e.metaKey) return;
      var step = { ArrowLeft: -5, ArrowRight: 5 }[e.code], loud = { ArrowUp: .05, ArrowDown: -.05 }[e.code];
      if (e.code === 'Space' || e.code === 'KeyK') toggle();
      else if (step) { if (known()) v.currentTime = Math.min(v.duration, Math.max(0, v.currentTime + step)); }
      else if (loud) { v.muted = false; v.volume = Math.min(1, Math.max(0, v.volume + loud)); }
      else if (e.code === 'KeyM') v.muted = !v.muted;
      else if (e.code === 'KeyF') fullScreen();
      else return;
      e.preventDefault();
      wake();
    });

    // Название страницы — от программы.
    title.textContent = document.title;
    function receive(e) {
      var t = String(e.data), i = t.indexOf('|'), k = t.slice(0, i), x = t.slice(i + 1);
      if (k === 'title') title.textContent = x;
    }

    // ── заглушка на месте видео ──
    var cover = s.cover = document.createElement('mybrowser-video');
    var root = cover.attachShadow({ mode: 'closed' });
    style(root, window, ':host{display:block!important}.box{position:absolute;inset:0;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:12px;'
      + 'overflow:hidden;background:#17171a;color:#d8d8dc;font:14px "Segoe UI",sans-serif;text-align:center;cursor:default}'
      + '.box>svg{width:36px;height:36px;color:#8a8a92;stroke-width:1.5}'
      + 'button{all:unset;box-sizing:border-box;padding:8px 16px;border-radius:8px;background:#3a3a40;color:#fff;cursor:pointer;transition:background .08s}button:hover{background:#4a4a52}' + SVG);
    var box = make(document, 'div', 'box', root);
    box.appendChild(icon(document, POP));
    make(document, 'div', '', box).textContent = T('video_window.placeholder');
    s.coverButton = make(document, 'button', '', box);
    s.coverButton.textContent = T('video_window.return_here');
    cover.style.cssText = 'all:initial;position:absolute;left:0;top:0;width:0;height:0;';
    var spot = [0, 0, 0, 0], raised = false;
    function place() {
      if (!v.isConnected) return;
      if (cover.parentNode !== v.parentNode) v.parentNode.insertBefore(cover, v.nextSibling);
      var a = v.getBoundingClientRect(), c = cover.getBoundingClientRect();
      if (!a.width) { cover.style.width = '0'; spot[2] = 0; return; }
      if (!c.width || !cover.offsetWidth) {
        spot = [v.offsetLeft, v.offsetTop, v.offsetWidth, v.offsetHeight];
        apply();
        c = cover.getBoundingClientRect();
        if (!c.width) return;
      }
      // Плеер бывает сдвинут или увеличен через transform — правим по тому, что вышло на экране.
      var kx = c.width / cover.offsetWidth, ky = c.height / cover.offsetHeight;
      var dx = (a.left - c.left) / kx, dy = (a.top - c.top) / ky, dw = (a.width - c.width) / kx, dh = (a.height - c.height) / ky;
      if (Math.abs(dx) + Math.abs(dy) + Math.abs(dw) + Math.abs(dh) > 1) {
        spot = [spot[0] + dx, spot[1] + dy, spot[2] + dw, spot[3] + dh];
        apply();
      }
      if (raised) return;
      // Заглушку закрывает что-то из самого плеера (обложка) — поднять.
      var z = w.getComputedStyle ? getComputedStyle(v).zIndex : 'auto';
      if (z !== 'auto') cover.style.zIndex = z;
      var r = s.coverButton.getBoundingClientRect(), x = r.left + r.width / 2, y = r.top + r.height / 2;
      var first = document.elementFromPoint(x, y);
      if (first && first !== cover && v.parentElement && v.parentElement.contains(first)) { cover.style.zIndex = '2147483647'; raised = true; }
    }
    function apply() {
      ['left', 'top', 'width', 'height'].forEach(function (k, i) { cover.style[k] = spot[i] + 'px'; });
    }
    place();
    var size = new ResizeObserver(place);
    size.observe(v);

    // ── конец ──
    var lost = 0;
    var watch = setInterval(function () {
      if (w.closed) { finish(); return; }
      if (swapped()) return;
      place();
      // Сайт убрал видео со страницы (перешли к другому разделу) — показывать больше нечего. Пустой плеер ждём дольше:
      // YouTube между рекламой и роликом остаётся без источника на несколько секунд.
      if (!v.isConnected) lost += 8;
      else if (!v.srcObject && (v.networkState === 0 || v.networkState === 3)) lost++;
      else lost = 0;
      if (lost >= 64) close();
    }, 300);
    on(window, 'pagehide', function () { close(); });
    w.addEventListener('pagehide', function () {
      if (!linked) report('Страница в окне с видео ушла до связи с программой; ' + state(v, w));
      setTimeout(function () { if (!swapped()) finish(); }, 0);
    });
    function swapped() {
      var other = false;
      try { other = !done && !w.closed && w.document !== d && !!w.document.body; } catch (e) {}
      if (other) { finish(); replaced(); }
      return other;
    }
    setTimeout(function () { if (!done && !linked) report('Окно с видео не связалось с программой; ' + state(v, w)); }, 3000);

    function finish() {
      if (done) return;
      done = true;
      if (cur === s) cur = null;
      clearInterval(watch);
      if (size) size.disconnect();
      off.forEach(function (f) { f(); });
      if (cover) cover.remove();
    }
    function close() {
      finish();
      post('close');
      try { w.close(); } catch (e) {}
    }
    function back() {
      finish();
      v.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' });
      try { v.focus({ preventScroll: true }); } catch (e) {}
      post('back');
    }

    link(0);
    sendRatio();
    paint();
    return s;
  }
})

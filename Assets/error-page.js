// Своя страница ошибки вместо страницы Microsoft Edge (ErrorPage.cs, docs/ARCHITECTURE.md, «Страница ошибки»).
// Выполняется при создании каждого документа, но работает только на внутренних страницах ошибок движка (chrome-error:).
// Страница движка остаётся под нашей, невидимая: из неё берётся точный код ошибки (он уточняется, пока движок проверяет DNS)
// и право открыть сайт с плохим сертификатом. Чего не узнали (предупреждение об опасном сайте) — показываем как есть.
(() => {
  if (location.protocol !== 'chrome-error:') return;

  const framed = window !== top;
  const cover = new CSSStyleSheet();
  // Прячем сразу, до разбора страницы: иначе она успевает мелькнуть.
  cover.replaceSync('html{visibility:hidden!important;background:#161616!important}body{background:#161616!important;overflow:hidden!important}');
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, cover];
  const uncover = () => { document.adoptedStyleSheets = document.adoptedStyleSheets.filter((s) => s !== cover); };

  const ICONS = {
    net: 'M2 8.8a15 15 0 0 1 20 0M5.2 12.4a10 10 0 0 1 13.6 0M8.5 16a5 5 0 0 1 7 0M12 19.5h.01M3 3l18 18',
    find: 'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14M16.2 16.2 21 21M9 9l4 4M13 9l-4 4',
    time: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18M12 7.5V12l3 2',
    lock: 'M6 11h12v9H6zM8.5 11V8a3.5 3.5 0 0 1 7 0v3M12 14.5v2',
    file: 'M6 3h8l4 4v14H6zM14 3v4h4M10 12l4 4M14 12l-4 4',
    stop: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18M5.6 5.6l12.8 12.8',
    warn: 'M12 4 2.8 20h18.4zM12 10v4.5M12 17.3h.01',
  };

  const RULES = [
    [/INTERNET_DISCONNECTED|NO_INTERNET/, 'net', 'Нет подключения к интернету', 'Проверьте Wi-Fi, кабель или VPN. Когда связь появится, обновите страницу.'],
    [/NETWORK_CHANGED|NETWORK_IO_SUSPENDED/, 'net', 'Сеть переключилась', 'Подключение сменилось, пока страница загружалась. Попробуйте ещё раз.'],
    [/PROXY|TUNNEL_CONNECTION|SOCKS|PAC_/, 'net', 'Прокси-сервер не отвечает', 'В Windows включён прокси, но связаться с ним не получается. Проверьте, запущен ли VPN, или отключите прокси в параметрах Windows: «Сеть и Интернет» → «Прокси-сервер».'],
    [/DNS_PROBE_FINISHED_(NXDOMAIN|BAD_CONFIG)|DNS_PROBE|NAME_NOT_RESOLVED|NAME_RESOLUTION|ICANN|DNS_/, 'find', 'Сайт не найден', 'Проверьте, нет ли опечатки в адресе. Если адрес верный, проверьте подключение к интернету или VPN.'],
    [/TIMED_OUT|HTTP ERROR (408|504)/, 'time', 'Сайт слишком долго не отвечает', 'Возможно, он перегружен или связь с ним нестабильна. Попробуйте ещё раз чуть позже.'],
    [/CONNECTION_REFUSED/, 'net', 'Сайт отклонил подключение', 'Сервер есть, но соединение не принимает. Возможно, сайт сейчас выключен.'],
    [/CONNECTION_(RESET|CLOSED|ABORTED|FAILED)|EMPTY_RESPONSE|ADDRESS_UNREACHABLE|HTTP2|QUIC|CONTENT_LENGTH|INCOMPLETE_CHUNKED|INVALID_RESPONSE/, 'net', 'Связь с сайтом прервалась', 'Сайт не ответил как положено. Попробуйте ещё раз, а если не поможет — проверьте интернет или VPN.'],
    [/TOO_MANY_REDIRECTS/, 'warn', 'Сайт зациклился', 'Он без конца перенаправляет с одной страницы на другую. Иногда помогает удалить данные этого сайта.'],
    [/FILE_NOT_FOUND/, 'file', 'Файл не найден', 'Возможно, его переместили, переименовали или удалили.'],
    [/ACCESS_DENIED|HTTP ERROR (401|403)/, 'stop', 'Доступ закрыт', 'У вас нет прав на просмотр этой страницы.'],
    [/BLOCKED_BY_(CLIENT|RESPONSE|ADMINISTRATOR|CSP)|BLOCKED_BY/, 'stop', 'Страница заблокирована', 'Её не дал открыть сам сайт, расширение или правило на этом компьютере.'],
    [/UNSAFE_PORT/, 'stop', 'Этот адрес открыть нельзя', 'Порт в адресе занят под другие службы, и браузер его не открывает.'],
    [/CACHE_MISS/, 'warn', 'Нужно отправить форму ещё раз', 'Страница была ответом на отправленную форму. Обновите её, чтобы отправить данные повторно.'],
    [/HTTP ERROR (404|410)/, 'find', 'Страница не найдена', 'На сайте нет страницы с таким адресом.'],
    [/HTTP ERROR 5/, 'warn', 'Ошибка на сайте', 'Сайт не смог обработать запрос. Это на его стороне — попробуйте позже.'],
    [/CERT|SSL|TLS/, 'lock', 'Не удалось установить защищённое соединение', 'Сайт неправильно настроил шифрование или соединению что-то мешает.'],
  ];
  const OTHER = ['', 'warn', 'Страница не открылась', 'Попробуйте ещё раз. Если не поможет, проверьте адрес и подключение.'];
  const CERT = [
    [/DATE_INVALID/, 'Срок сертификата сайта не подходит', 'Сертификат просрочен или ещё не начал действовать. Проверьте и дату на компьютере.'],
    [/COMMON_NAME/, 'Сертификат выдан другому сайту', 'Возможно, сайт неправильно настроен — или кто-то выдаёт себя за него.'],
    [/AUTHORITY/, 'Сертификату сайта нельзя доверять', 'Его выдал неизвестный издатель. Так бывает у домашних устройств и внутренних сайтов.'],
    [/REVOKED/, 'Сертификат сайта отозван', 'Издатель отозвал его: пользоваться этим сайтом небезопасно.'],
  ];

  const CSS = `
    :host{all:initial;position:fixed;inset:0;z-index:2147483647;visibility:visible!important;background:#161616;color:#e8e8e8;color-scheme:dark;overflow:auto;
      display:flex!important;font:14px/1.55 "Segoe UI Variable Text","Segoe UI",sans-serif}
    main{margin:auto;padding:32px;max-width:460px;text-align:center;box-sizing:border-box}
    svg{width:56px;height:56px;fill:none;stroke:ACCENT;stroke-width:1.4;stroke-linecap:round;stroke-linejoin:round}
    h1{margin:20px 0 8px;font-size:22px;font-weight:600;line-height:1.3}
    p{margin:0;color:#a8a8a8}
    .buttons{display:flex;gap:8px;justify-content:center;flex-wrap:wrap;margin-top:24px}
    button{font:inherit;color:#e8e8e8;background:#2a2a2a;border:0;border-radius:16px;height:32px;padding:0 18px;cursor:pointer}
    button:hover{background:#333}
    button.main{background:ACCENT;color:#161616}
    button.main:hover{filter:brightness(.92)}
    button:focus-visible{outline:2px solid #e8e8e8;outline-offset:2px}
    .code{margin-top:24px;font-size:12px;color:#888;user-select:text}
    main.small{padding:8px} .small svg{width:24px;height:24px} .small h1{font-size:13px;margin:4px 0 0} .small p,.small .buttons,.small .code{display:none}`;

  let host = null, main = null, shown = '';

  function el(name, text, cls) {
    const e = document.createElement(name);
    if (text) e.textContent = text;
    if (cls) e.className = cls;
    return e;
  }
  function button(text, run, primary) {
    const b = el('button', text, primary ? 'main' : '');
    b.addEventListener('click', run);
    return b;
  }

  function show(code, [, icon, title, text], proceed) {
    if (code === shown) return;
    shown = code;
    if (!host) {
      host = document.createElement('mybrowser-error');
      const root = host.attachShadow({ mode: 'closed' });
      const css = new CSSStyleSheet();
      css.replaceSync(CSS.replaceAll('ACCENT', '/*accent*/'));
      root.adoptedStyleSheets = [css];
      root.append(main = el('main'));
      document.documentElement.append(host);
    }
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', ICONS[icon]);
    svg.append(path);
    const buttons = el('div', '', 'buttons');
    if (proceed && history.length > 1) buttons.append(button('Вернуться назад', () => history.back(), true));
    buttons.append(button('Попробовать ещё раз', () => location.reload(), !buttons.childElementCount));
    if (proceed) buttons.append(button('Всё равно открыть', proceed));
    main.className = framed ? 'small' : '';
    main.replaceChildren(svg, el('h1', title), el('p', text), buttons, el('div', code, 'code'));
  }

  /** Что показывает движок: true — узнали и показали своё. */
  function read() {
    const code = (document.querySelector('.error-code, #error-code')?.textContent || '').trim();
    const controller = window.certificateErrorPageController; // есть на всех страницах ошибок
    if (document.body?.matches('.ssl, .bad-clock')) { // предупреждение о сертификате
      // Сайт со строгим режимом (HSTS): движок обход не разрешает и ссылку не показывает (подпись у неё пустая).
      const allowed = !!document.getElementById('proceed-link')?.textContent.trim();
      const kind = code.replace(/^net::/i, '') || (document.body.matches('.bad-clock') ? 'ERR_CERT_DATE_INVALID' : '');
      if (!kind) return false;
      const rule = CERT.find((r) => r[0].test(kind));
      show(kind, ['', 'lock', rule?.[1] || 'Соединение с сайтом не защищено', (rule?.[2] || 'С его сертификатом что-то не так.') + ' Не вводите здесь пароли и данные карт.'],
        allowed && controller ? () => controller.proceed() : null);
      return true;
    }
    if (!/^[A-Z][A-Z0-9_]+$|^HTTP ERROR \d+$/.test(code)) return false;
    show(code, !navigator.onLine && /DNS|NAME|ADDRESS_UNREACHABLE/.test(code) ? RULES[0] : RULES.find((r) => r[0].test(code)) || OTHER, null);
    return true;
  }

  function start() {
    const until = performance.now() + 1000;
    (function look() {
      let ok = false;
      try { ok = read(); } catch { uncover(); host?.remove(); return; }
      if (!ok) { if (performance.now() < until) setTimeout(look, 20); else uncover(); return; }
      // «Проверяем DNS…» сменяется точной причиной через секунду-другую.
      new MutationObserver(() => { try { read(); } catch { /* остаётся прежний текст */ } })
        .observe(document.body, { subtree: true, childList: true, characterData: true });
    })();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start); else start();
})();

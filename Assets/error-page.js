// Our own error page instead of the Microsoft Edge one (ErrorPage.cs, docs/ARCHITECTURE.md, "Error page").
// Runs when every document is created, but works only on the engine's internal error pages (chrome-error:).
// The engine page stays under ours, invisible: the exact error code is taken from it (it gets refined while the engine checks DNS)
// and the right to open a site with a bad certificate. What we did not recognize (dangerous site warning) is shown as is.
(() => {
  if (location.protocol !== 'chrome-error:') return;

  const framed = window !== top;
  const cover = new CSSStyleSheet();
  // Hide at once, before the page is parsed: otherwise it flashes.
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

  // Texts are in Locales/<language>.json: error_page.<name>.title and .text; ErrorPage.cs writes them in. The third item in the line is the name.
  // l10n-keys: error_page.*
  const TEXTS = /*texts*/;
  const T = (key) => TEXTS['error_page.' + key] || key;

  const RULES = [
    [/INTERNET_DISCONNECTED|NO_INTERNET/, 'net', 'offline'],
    [/NETWORK_CHANGED|NETWORK_IO_SUSPENDED/, 'net', 'network_changed'],
    [/PROXY|TUNNEL_CONNECTION|SOCKS|PAC_/, 'net', 'proxy'],
    [/DNS_PROBE_FINISHED_(NXDOMAIN|BAD_CONFIG)|DNS_PROBE|NAME_NOT_RESOLVED|NAME_RESOLUTION|ICANN|DNS_/, 'find', 'not_found'],
    [/TIMED_OUT|HTTP ERROR (408|504)/, 'time', 'timeout'],
    [/CONNECTION_REFUSED/, 'net', 'refused'],
    [/CONNECTION_(RESET|CLOSED|ABORTED|FAILED)|EMPTY_RESPONSE|ADDRESS_UNREACHABLE|HTTP2|QUIC|CONTENT_LENGTH|INCOMPLETE_CHUNKED|INVALID_RESPONSE/, 'net', 'interrupted'],
    [/TOO_MANY_REDIRECTS/, 'warn', 'redirects'],
    [/FILE_NOT_FOUND/, 'file', 'file_not_found'],
    [/ACCESS_DENIED|HTTP ERROR (401|403)/, 'stop', 'access_denied'],
    [/BLOCKED_BY_(CLIENT|RESPONSE|ADMINISTRATOR|CSP)|BLOCKED_BY/, 'stop', 'blocked'],
    [/UNSAFE_PORT/, 'stop', 'unsafe_port'],
    [/CACHE_MISS/, 'warn', 'resubmit'],
    [/HTTP ERROR (404|410)/, 'find', 'page_not_found'],
    [/HTTP ERROR 5/, 'warn', 'server_error'],
    [/CERT|SSL|TLS/, 'lock', 'insecure'],
  ];
  const OTHER = ['', 'warn', 'other'];
  const CERT = [
    [/DATE_INVALID/, 'cert_date'],
    [/COMMON_NAME/, 'cert_name'],
    [/AUTHORITY/, 'cert_authority'],
    [/REVOKED/, 'cert_revoked'],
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

  function show(code, [, icon, name], proceed) {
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
    if (proceed && history.length > 1) buttons.append(button(T('back_button'), () => history.back(), true));
    buttons.append(button(T('retry_button'), () => location.reload(), !buttons.childElementCount));
    if (proceed) buttons.append(button(T('proceed_button'), proceed));
    main.className = framed ? 'small' : '';
    main.replaceChildren(svg, el('h1', T(name + '.title')), el('p', T(name + '.text')), buttons, el('div', code, 'code'));
  }

  /** What the engine shows: true if recognized and ours was shown. */
  function read() {
    const code = (document.querySelector('.error-code, #error-code')?.textContent || '').trim();
    const controller = window.certificateErrorPageController; // present on all error pages
    if (document.body?.matches('.ssl, .bad-clock')) { // certificate warning
      // A site with strict mode (HSTS): the engine does not allow bypass and shows no link (its caption is empty).
      const allowed = !!document.getElementById('proceed-link')?.textContent.trim();
      const kind = code.replace(/^net::/i, '') || (document.body.matches('.bad-clock') ? 'ERR_CERT_DATE_INVALID' : '');
      if (!kind) return false;
      const rule = CERT.find((r) => r[0].test(kind));
      show(kind, ['', 'lock', rule?.[1] || 'cert_other'],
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
      // "Checking DNS…" is replaced by the exact reason after a second or two.
      new MutationObserver(() => { try { read(); } catch { /* the old text stays */ } })
        .observe(document.body, { subtree: true, childList: true, characterData: true });
    })();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start); else start();
})();

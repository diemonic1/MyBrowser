// In-place page translation. Lives in a separate "world" of the page (Page.createIsolatedWorld): the site does not see or break it.
// The program itself takes phrases (next) and returns the translation (apply), see PageTranslation.cs. Only the text
// of nodes changes, the site's markup and handlers stay in place.
(() => {
  if (globalThis.__mbTranslate) return;

  const SKIP = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'TEXTAREA', 'INPUT', 'SELECT', 'SVG', 'MATH', 'CANVAS', 'IFRAME',
    'OBJECT', 'VIDEO', 'AUDIO', 'PRE', 'MYBROWSER-SELECTION']);
  const KEEP = new Set(['CODE', 'KBD', 'SAMP', 'VAR', 'TT']);
  const ICONS = /(^|\s)(material-icons|material-symbols|google-symbols|notranslate|skiptranslate)/;
  const LETTER = /\p{L}/u;
  const tag = (e) => e.tagName.toUpperCase();

  function off(e) { // the site asks not to translate, an input field, icon letters
    return SKIP.has(tag(e)) || e.isContentEditable || refuses(e);
  }
  function refuses(e) {
    const t = e.getAttribute('translate');
    if (t === 'no') return true;
    const c = e.getAttribute('class');
    return !!c && ICONS.test(c);
  }
  const inline = (e) => { const d = getComputedStyle(e).display; return d === 'inline' || d === 'contents' || d === 'ruby'; };
  const alive = (n) => (n.nodeType === 2 ? !!n.ownerElement && n.ownerElement.isConnected : n.isConnected);
  const elementOf = (n) => (n.nodeType === 1 ? n : n.nodeType === 2 ? n.ownerElement : n.parentElement);
  const parentOf = (n) => n.parentElement || (n.getRootNode() instanceof ShadowRoot ? n.getRootNode().host : null);

  let on = false;
  let pinned = new WeakSet();    // list items given a value for the time of translation
  let done = new WeakMap();      // node → { o: original, t: translation }
  let waiting = new WeakMap();   // node → text being translated now
  let units = new WeakMap();     // block → phrases waiting for the block to show
  let queue = [], sent = new Map(), nextId = 1, wake = null, timer = 0;
  let io = null, mo = null, dirty = new Set();

  // ───────── collecting phrases: the text of a block with its nested links and emphasis is one phrase ─────────

  function collect(root) {
    const blocks = new Map();
    let group = [];
    const flush = (block) => {
      const nodes = group;
      group = [];
      if (!needed(nodes)) return;
      if (!blocks.has(block)) blocks.set(block, []);
      blocks.get(block).push(nodes);
    };
    const walk = (node, block, keep) => {
      for (let c = node.firstChild; c; c = c.nextSibling) {
        if (c.nodeType === 3) {
          if (c.nodeValue || done.has(c)) group.push({ n: c, keep, bare: c.parentNode === block });
          continue;
        }
        if (c.nodeType !== 1) continue;
        const name = tag(c);
        if (name === 'BR' || name === 'HR') { flush(block); continue; }
        if (name === 'SELECT') { if (!inline(c)) flush(block); if (!keep) pick(c); continue; }
        if (off(c)) {
          if (inline(c) && !SKIP.has(name) && c.textContent.length < 200) walk(c, block, true);
          else if (!inline(c)) flush(block);
          continue;
        }
        if (KEEP.has(name) && inline(c)) { walk(c, block, true); continue; }
        if (c.shadowRoot) { flush(block); walk(c.shadowRoot, c, keep); flush(c); observe(c.shadowRoot); }
        if (inline(c)) walk(c, block, keep);
        else { flush(block); walk(c, c, keep); flush(c); }
      }
    };
    const start = root instanceof ShadowRoot ? root.host : root;
    walk(root, start, false);
    flush(start);
    for (const [block, list] of blocks) awaitShown(block, list);
  }

  /** Whether the phrase has anything to translate. Empty nodes at the edges are removed: the translator does not need them. */
  function needed(nodes) {
    if (!nodes.some((p) => !p.keep && LETTER.test(source(p.n)))) return false;
    if (nodes.every((p) => p.keep || !LETTER.test(source(p.n)) || fresh(p.n))) return false;
    while (nodes.length && !source(nodes[0].n).trim()) nodes.shift();
    while (nodes.length && !source(nodes[nodes.length - 1].n).trim()) nodes.pop();
    return nodes.length > 0;
  }

  function awaitShown(block, list) {
    units.set(block, list);
    io.unobserve(block);
    io.observe(block);
  }

  // ───────── drop-down list: each item is a phrase; they wait for the list itself to show (items have no place on the page) ─────────

  function pick(select) {
    if (refuses(select)) return;
    const list = [];
    for (const e of select.querySelectorAll('option, optgroup')) {
      if (refuses(e) || (e.parentElement !== select && refuses(e.parentElement))) continue;
      const label = e.getAttributeNode('label'); // if present, it is shown, not the item text
      let nodes = [];
      if (label && label.nodeValue) nodes.push({ n: label, keep: false, bare: true });
      else if (tag(e) === 'OPTION') {
        textNodes(e, (n) => nodes.push({ n, keep: false, bare: n.parentNode === e }));
        // The site changed the item text: the old value no longer suits it.
        if (pinned.has(e) && nodes.some((p) => done.has(p.n) && done.get(p.n).t !== p.n.nodeValue)) unpin(e);
      }
      if (needed(nodes)) list.push(nodes);
    }
    if (list.length) awaitShown(select, list);
  }

  /** An item without value sends its text to the site. So that the site does not get the translation, value is the original text meanwhile. */
  function pin(n) {
    const option = n.nodeType === 3 && n.parentElement && n.parentElement.closest('option');
    if (!option || option.hasAttribute('value')) return;
    let text = '';
    textNodes(option, (x) => { text += source(x); });
    option.setAttribute('value', text.replace(/[\t\n\f\r ]+/g, ' ').trim());
    pinned.add(option);
  }
  function unpin(option) {
    pinned.delete(option);
    option.removeAttribute('value');
  }

  const source = (n) => { const d = done.get(n); return d && d.t === n.nodeValue ? d.o : n.nodeValue; };
  const fresh = (n) => { const d = done.get(n); return !!d && d.t === n.nodeValue || waiting.get(n) === n.nodeValue; };

  function seen(entries) {
    for (const e of entries) {
      if (!e.isIntersecting) continue;
      io.unobserve(e.target);
      const list = units.get(e.target);
      units.delete(e.target);
      if (list) for (const nodes of list) {
        for (const p of nodes) if (!p.keep) waiting.set(p.n, p.n.nodeValue);
        queue.push(nodes);
      }
    }
    pump();
  }

  function pump() {
    if (!wake || !queue.length || timer) return;
    timer = setTimeout(() => {
      timer = 0;
      if (!wake || !queue.length) return;
      const batch = [];
      let size = 0;
      while (queue.length && batch.length < 60 && size < 4000) {
        const nodes = queue.shift();
        if (!nodes.every((p) => alive(p.n))) { for (const p of nodes) waiting.delete(p.n); continue; }
        const pre = getComputedStyle(parentOf(nodes[0].n) || document.body).whiteSpace.startsWith('pre');
        const parts = nodes.map((p) => {
          const text = source(p.n);
          size += text.length;
          return { t: pre ? text.replace(/[^\S\n]+/g, ' ') : text.replace(/\s+/g, ' '), b: p.bare, k: p.keep };
        });
        batch.push({ nodes: nodes.map((p) => ({ n: p.n, keep: p.keep, was: p.n.nodeValue, o: source(p.n) })), parts });
      }
      if (!batch.length) return;
      const id = nextId++;
      sent.set(id, batch);
      const w = wake;
      wake = null;
      w(JSON.stringify({ id, phrases: batch.map((b) => b.parts) }));
    }, 25);
  }

  // ───────── the page changes by itself: feed, chat, menu ─────────

  const options = { subtree: true, childList: true, characterData: true };
  const watched = new WeakSet();
  function observe(root) {
    if (watched.has(root)) return;
    watched.add(root);
    mo.observe(root, options);
  }

  function blockOf(n) {
    let e = n.nodeType === 1 ? n : parentOf(n);
    while (e && e !== document.body && inline(e)) e = parentOf(e);
    return e;
  }

  let dirtyTimer = 0;
  function changed(records) {
    for (const r of records) {
      if (r.type === 'characterData') { if (!fresh(r.target)) dirty.add(r.target); }
      else for (const n of r.addedNodes) if (n.nodeType === 1 || n.nodeType === 3) dirty.add(n);
    }
    if (dirty.size && !dirtyTimer) dirtyTimer = setTimeout(rescan, 80);
  }

  function rescan() {
    dirtyTimer = 0;
    if (!on) return;
    const roots = new Set(), selects = new Set();
    for (const n of dirty) {
      if (!alive(n)) continue;
      const near = elementOf(n), select = near && near.closest('select');
      const b = select || blockOf(n);
      if (!b) continue;
      let skip = false;
      for (let e = select ? parentOf(select) : b; e && !skip; e = parentOf(e)) skip = off(e) || KEEP.has(tag(e));
      if (!skip) (select ? selects : roots).add(b);
    }
    dirty.clear();
    selects.forEach(pick);
    for (const b of roots) {
      let inside = false;
      for (let e = parentOf(b); e && !inside; e = parentOf(e)) inside = roots.has(e);
      if (!inside) { if (b.shadowRoot) { collect(b.shadowRoot); observe(b.shadowRoot); } collect(b); }
    }
  }

  function textNodes(root, visit, element) {
    const w = document.createTreeWalker(root, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT);
    for (let n = w.nextNode(); n; n = w.nextNode()) {
      if (n.nodeType === 3) { visit(n); continue; }
      if (element) element(n);
      if (n.shadowRoot) textNodes(n.shadowRoot, visit, element);
    }
  }

  function restore() {
    on = false;
    if (io) io.disconnect();
    if (mo) mo.disconnect();
    clearTimeout(timer); clearTimeout(dirtyTimer);
    timer = dirtyTimer = 0;
    const back = (n) => {
      const d = n && done.get(n);
      if (d && d.t === n.nodeValue) n.nodeValue = d.o;
    };
    if (document.body) textNodes(document.body, back, (e) => {
      const name = tag(e);
      if (name !== 'OPTION' && name !== 'OPTGROUP') return;
      back(e.getAttributeNode('label'));
      if (pinned.has(e)) unpin(e);
    });
    done = new WeakMap(); waiting = new WeakMap(); units = new WeakMap();
    queue = []; sent.clear(); dirty.clear();
    if (wake) { wake(''); wake = null; }
  }

  globalThis.__mbTranslate = {
    /** The longest lines of the page: the program determines the language by them (on the computer, without network). */
    sample() {
      if (on) restore(); // the page returned from the back/forward memory in translated state
      const root = document.documentElement;
      const no = root.getAttribute('translate') === 'no' || root.classList.contains('notranslate')
        || !!document.querySelector('meta[name="google"][content="notranslate"], meta[name="google"][value="notranslate"]');
      const found = [];
      let steps = 0;
      if (document.body) {
        const w = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT, (n) =>
          n.nodeType === 1 ? (off(n) || KEEP.has(tag(n)) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_SKIP) : NodeFilter.FILTER_ACCEPT);
        for (let n = w.nextNode(); n && steps < 6000; n = w.nextNode()) {
          steps++;
          const t = n.nodeValue.replace(/\s+/g, ' ').trim();
          if (t.length < 3 || !LETTER.test(t)) continue;
          const p = n.parentElement;
          if (p && p.checkVisibility && !p.checkVisibility()) continue;
          found.push(t);
        }
      }
      // Short captions (menus, buttons) as one piece: their language cannot be determined one by one.
      const long = found.filter((t) => t.length >= 25).sort((a, b) => b.length - a.length).slice(0, 25).map((t) => t.slice(0, 300));
      const short = found.filter((t) => t.length < 25).slice(0, 60).join(', ');
      if (short) long.push(short.slice(0, 600));
      return JSON.stringify({ lang: root.lang || '', no, chunks: long });
    },
    start() {
      restore();
      on = true;
      io = new IntersectionObserver(seen, { rootMargin: '600px 200px' });
      mo = new MutationObserver(changed);
      if (!document.body) return;
      observe(document.body);
      collect(document.body);
    },
    /** Waits until untranslated text appears on the screen; an empty string: translation is off. */
    next() {
      if (!on) return Promise.resolve('');
      return new Promise((r) => { if (wake) wake(''); wake = r; pump(); });
    },
    apply(id, texts) {
      const batch = sent.get(id);
      sent.delete(id);
      if (!on || !batch) return;
      batch.forEach((u, i) => u.nodes.forEach((p, j) => {
        if (p.keep) return;
        waiting.delete(p.n);
        // While the phrase was being translated, the site changed it: the new text is already in the queue (mutation observer).
        if (p.n.nodeValue !== p.was) { if (alive(p.n) && !fresh(p.n)) changed([{ type: 'characterData', target: p.n }]); return; }
        const t = texts[i][j];
        if (t !== p.was) pin(p.n);
        done.set(p.n, { o: p.o, t });
        if (t !== p.was) p.n.nodeValue = t;
      }));
    },
    restore,
  };
})();

"use strict";

/* =========================================================
   UTILITIES
========================================================= */

const $ = (s, r = document) => r.querySelector(s);
const el = (tag, cls, text) => {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text != null) e.textContent = text;
  return e;
};
// Texts are tablo.* keys from Locales/<language>.json, TabloPage.cs writes them into the page. Substitution: T("key", { name: value }).
let TEXTS = {};
try { TEXTS = JSON.parse($("#mb-texts").textContent); } catch {}
const LANG = document.documentElement.lang;
const CLOCK = $("#mb-texts")?.dataset.clock || "h23"; // h23 or h12, like the rest of the program
function parts(key, values) {
  let text = TEXTS[key] ?? key;
  if (typeof text === "object") text = text[new Intl.PluralRules(text["@"]).select(Number(values.count))] ?? text.other;
  return text.split(/(\{\w+\})/).map(p => /^\{\w+\}$/.test(p) && p.slice(1, -1) in values ? values[p.slice(1, -1)] : p);
}
const T = (key, values = {}) => parts(key, values).join("");
const uid = () => Math.random().toString(36).slice(2, 10);
const clone = o => JSON.parse(JSON.stringify(o));

function hexToRgba(hex, a = 1) {
  let h = (hex || "#000").replace("#", "");
  if (h.length === 3) h = h.split("").map(c => c + c).join("");
  const n = parseInt(h, 16);
  return `rgba(${(n >> 16) & 255},${(n >> 8) & 255},${n & 255},${a})`;
}
function isLight(hex) {
  let h = (hex || "#fff").replace("#", "");
  if (h.length === 3) h = h.split("").map(c => c + c).join("");
  const n = parseInt(h, 16);
  const r = (n >> 16) & 255, g = (n >> 8) & 255, b = n & 255;
  return (r * 299 + g * 587 + b * 114) / 1000 > 160;
}
function normUrl(u) {
  u = (u || "").trim();
  if (!u) return "";
  if (!/^[a-z][a-z0-9+.-]*:/i.test(u)) u = "https://" + u;
  return u;
}
function hostOf(u) {
  try { return new URL(normUrl(u)).hostname.replace(/^www\./, ""); } catch { return ""; }
}
function getPath(o, p) { return p.split(".").reduce((a, k) => (a == null ? a : a[k]), o); }
function setPath(o, p, v) {
  const ks = p.split("."); const last = ks.pop();
  ks.reduce((a, k) => a[k], o)[last] = v;
}
function deepMerge(base, over) {
  if (Array.isArray(base) || typeof base !== "object" || base === null) return over === undefined ? base : over;
  const out = { ...base };
  if (over && typeof over === "object") {
    for (const k of Object.keys(over)) {
      out[k] = k in base ? deepMerge(base[k], over[k]) : over[k];
    }
  }
  return out;
}

/* =========================================================
   FILE STORE (IndexedDB), for wallpapers
========================================================= */

const idb = {
  _db: null,
  open() {
    if (this._db) return Promise.resolve(this._db);
    return new Promise((res, rej) => {
      const r = indexedDB.open("tablo", 1);
      r.onupgradeneeded = () => r.result.createObjectStore("files");
      r.onsuccess = () => { this._db = r.result; res(r.result); };
      r.onerror = () => rej(r.error);
    });
  },
  async tx(mode, fn) {
    const db = await this.open();
    return new Promise((res, rej) => {
      const t = db.transaction("files", mode);
      const req = fn(t.objectStore("files"));
      t.oncomplete = () => res(req && req.result);
      t.onerror = () => rej(t.error);
    });
  },
  get(k) { return this.tx("readonly", s => s.get(k)); },
  set(k, v) { return this.tx("readwrite", s => s.put(v, k)); },
  del(k) { return this.tx("readwrite", s => s.delete(k)); },
};

/* =========================================================
   CONNECTION WITH THE BROWSER
   MyBrowser keeps settings and wallpaper in profile files (TabloPage.cs): this way they get into its export and sync.
   On opening they are already written into the page (#mb-data), after that "mb:tablo|{json}" messages.
========================================================= */

const host = window.chrome && window.chrome.webview;
let stored = { settings: null, wallpaper: null, search: null };
try { stored = JSON.parse($("#mb-data").textContent); } catch {}

function tell(message) { if (host) host.postMessage("mb:tablo|" + JSON.stringify(message)); }
if (host) host.addEventListener("message", e => {
  if (typeof e.data !== "string" || !e.data.startsWith("mb:tablo|")) return;
  const m = JSON.parse(e.data.slice(9));
  if (m.op === "found") showBookmarks(m);
  else if (m.op === "services") showServices(m);
  else if (m.op === "web") showWeb(m);
  else if (m.op === "data") takeData(m);
  else if (m.op === "weather") takeWeather(m);
  else if (m.op === "cities") showCities(m);
  else if (m.op === "show") showAsked(m);
});

const toBase64 = blob => new Promise((res, rej) => {
  const fr = new FileReader();
  fr.onload = () => res(fr.result.slice(fr.result.indexOf(",") + 1));
  fr.onerror = () => rej(fr.error);
  fr.readAsDataURL(blob);
});

// settings changed in another window or on another device
let waiting = null;
function takeData(m) {
  // the search engine and buttons are not edited here, nothing to wait for
  if (JSON.stringify(m.search) !== JSON.stringify(stored.search)) { stored.search = m.search; renderSearchButtons(); }
  // tile editing is open or something was just changed here: it waits, one's own edit is newer
  if (saveTimer || dlg.classList.contains("open")) { waiting = m; return; }
  waiting = null;
  // the untouched set of a new profile gave way to the one the profile has on other devices (Core/TabloDefaults.cs)
  const dropped = !m.settings && stored.settings && !stored.settings.clock;
  stored = { settings: m.settings, wallpaper: m.wallpaper, search: m.search };
  if (dropped || m.settings && JSON.stringify(m.settings) !== JSON.stringify(S)) {
    if (openFolderId) closeFolder(true);
    loadSettings(); applySettings(); updateClock(); renderMain(); renderTab();
  }
  loadWallpaper();
}

// Settings used to live in the page itself (localStorage and IndexedDB). Hand them to the browser once;
// the old records themselves are not touched, they are a backup copy.
async function moveOldSettings() {
  if (!host || stored.settings || !localStorage.getItem(LS_KEY)) return;
  if (S.wallpaper.custom) {
    try {
      const blob = await idb.get("wallpaper");
      if (blob) tell({ op: "wallpaper", image: await toBase64(blob) });
    } catch (e) { console.warn(e); }
  }
  stored.settings = clone(S);
  tell({ op: "save", settings: S });
}

/* =========================================================
   BRANDS: tile color and logo are substituted by address
========================================================= */

// re is checked against the domain, rp against "domain/path" (for Yandex services on one domain).
// bg may be a gradient, then bgc is its main color for the editor.
const YA = "(?:yandex\\.(?:ru|com|by|kz)|ya\\.ru)";
const BRANDS = [
  { re: /(^|\.)(vk\.com|vk\.ru|vkontakte\.ru)$/, bg: "#1263BF", fg: "#ffffff", logo: "logo-vk.png", logoH: 38 },
  { re: /(^|\.)(youtube\.com|youtu\.be)$/, bg: "#C91313", fg: "#ffffff", logo: "logo-youtube.png", logoH: 36 },
  { re: /(^|\.)mvideo\.ru$/, bg: "#E31235", fg: "#ffffff", label: false,
    word: [["М.ВИДЕО"]], wf: "'Arial Black',Arial,sans-serif", ww: 900, ws: 21, wi: true },
  { re: /(^|\.)ozon\.(ru|com)$/, bg: "#005BFF", fg: "#ffffff",
    word: [["OZON"]], wf: "Arial,sans-serif", ww: 800, ws: 24, ls: "0.06em" },
  { re: /(^|\.)(wildberries\.ru|wb\.ru)$/, bg: "linear-gradient(135deg,#CB11AB,#7A1DB8)", bgc: "#CB11AB", fg: "#ffffff",
    logo: "icons/wb.png", logoH: 34 },
  { re: /(^|\.)megamarket\.ru$/, bg: "#8654CC", fg: "#ffffff", label: false,
    word: [["Megamarket"]], wf: "'Segoe UI',Arial,sans-serif", ww: 700, ws: 15 },
  { re: /(^|\.)aliexpress\.(ru|com|us)$/, bg: "#E43225", fg: "#ffffff", label: false,
    word: [["AliExpress"]], wf: "'Segoe UI',Arial,sans-serif", ww: 400, ws: 25 },
  { re: /(^|\.)lamoda\.ru$/, bg: "#111111", fg: "#ffffff", label: false,
    word: [["lamoda"]], wf: "'Segoe UI',Arial,sans-serif", ww: 500, ws: 25 },
  { re: /(^|\.)dns-shop\.ru$/, bg: "#FC8507", fg: "#ffffff", label: false,
    word: [["DNS"]], wf: "'Arial Black',Arial,sans-serif", ww: 900, ws: 26, ls: "0.12em" },
  // Yandex services
  { rp: new RegExp(`^(market\\.${YA}|${YA}/market)`), bg: "#FF5226", fg: "#ffffff", logo: "icons/market.png", logoH: 42 },
  { rp: new RegExp(`^(images\\.${YA}|${YA}/images)`), bg: "linear-gradient(160deg,#FF8A73,#FFD3C9)", bgc: "#FFB3A3", fg: "#3A1A14",
    logo: "icons/images.png", logoH: 46 },
  { rp: new RegExp(`^(maps\\.${YA}|${YA}/maps)`), bg: "#FC3F1D", fg: "#ffffff", logo: "icons/maps.png", logoH: 44 },
  { rp: new RegExp(`^(pogoda\\.${YA}|${YA}/pogoda)`), bg: "linear-gradient(160deg,#C9E5FF,#A9CCFF)", bgc: "#BAD7FF", fg: "#1D2B44",
    logo: "icons/pogoda.png", logoH: 46 },
  { rp: new RegExp(`^(translate\\.${YA}|${YA}/translate)`), bg: "linear-gradient(115deg,#FF3B30 50%,#232323 50%)", bgc: "#FF3B30",
    fg: "#ffffff", logo: "icons/translate.png", logoH: 42 },
  { rp: new RegExp(`^mail\\.${YA}`), bg: "linear-gradient(160deg,#FFE9A8,#FFD36B)", bgc: "#FFE08A", fg: "#3D2A00",
    logo: "icons/mail.png", logoH: 38 },
  { rp: new RegExp(`^(disk\\.${YA}|disk\\.360\\.yandex)`), bg: "#89A7FF", fg: "#ffffff", logo: "icons/disk.png", logoH: 36 },
  { rp: new RegExp(`^(taxi\\.${YA}|go\\.${YA})`), bg: "#000000", fg: "#ffffff", logo: "icons/taxi.png", logoH: 38 },
  { re: /(^|\.)auto\.ru$/, bg: "#FF1700", fg: "#ffffff", logo: "icons/autoru.png", logoH: 30 },
  { rp: new RegExp(`^music\\.${YA}`), bg: "#000000", fg: "#ffffff", logo: "icons/music.png", logoH: 44 },
  { rp: new RegExp(`^eda\\.${YA}`), bg: "#FFE100", fg: "#000000", logo: "icons/eda.png", logoH: 42 },
  { rp: new RegExp(`^${YA}/?$`), bg: "#F8604A", fg: "#ffffff", logo: "icons/ya.png", logoH: 40 },
];
function brandFor(url) {
  let host = "", path = "";
  try { const u = new URL(normUrl(url)); host = u.hostname.replace(/^www\./, ""); path = u.pathname; } catch { return null; }
  const hp = host + path;
  return BRANDS.find(b => b.re ? b.re.test(host) : b.rp.test(hp)) || null;
}

/* =========================================================
   DEFAULT SETTINGS
========================================================= */

// the values and standard tiles themselves are in panel.js
const DEFAULTS = PANEL.defaults;
const withId = it => ({ ...it, id: uid(), ...(it.items && { items: it.items.map(withId) }) });
const defaultItems = () => PANEL.items.map(withId); // the profile has no settings of its own
// "Restore defaults" is the set of the language the program is in now (like TabloDefaults.Items)
const languageItems = () => ((PANEL.sets[LANG.split("-")[0]] || PANEL.sets["*"]).items || PANEL.items).map(withId);

const LS_KEY = "tablo.settings.v2";
let S;
function loadSettings() {
  let saved = stored.settings;
  if (!saved) try { saved = JSON.parse(localStorage.getItem(LS_KEY) || "null"); } catch {}
  S = deepMerge(clone(DEFAULTS), saved || {});
  if (!Array.isArray(S.items)) S.items = defaultItems();
  // the tablo used to have its own search engine and buttons
  delete S.search.engine;
  delete S.search.buttons;
  // old saved font names are mapped to the built-in Tablo Sans
  for (const key of ["clock.font", "date.font", "search.font"]) {
    const v = getPath(S, key);
    if (typeof v === "string" && v.startsWith("Yandex Sans ")) setPath(S, key, v.replace(/^Yandex Sans /, "Tablo Sans "));
    // Special Sans was replaced by Special Sans Digits, which fits only the clock (same as TabloPage.FixFonts)
    const only = PANEL.fonts.find(f => f[0] === v)?.[2];
    if (v === "Special Sans" || only && only !== key) setPath(S, key, getPath(DEFAULTS, key));
  }
}
let saveTimer;
function save() {
  waiting = null;
  clearTimeout(saveTimer);
  saveTimer = setTimeout(flushSave, 150);
}

function flushSave() {
  if (!saveTimer) return;
  clearTimeout(saveTimer);
  saveTimer = null;
  stored.settings = clone(S);
  tell({ op: "save", settings: S });
  if (waiting) takeData(waiting);
}
window.addEventListener("pagehide", flushSave);

/* =========================================================
   FONTS
========================================================= */

const FONTS = [
  { name: "Segoe UI" }, { name: "Arial" }, { name: "Verdana" }, { name: "Tahoma" },
  { name: "Trebuchet MS" }, { name: "Georgia" }, { name: "Times New Roman" },
  { name: "Consolas" }, { name: "Courier New" }, { name: "Bahnschrift" }, { name: "Impact" },
  { name: "Inter", g: "wght@100..900" }, { name: "Roboto", g: "wght@100..900" },
  { name: "Roboto Thin", family: "Roboto", w: 100, g: "wght@100..900" },
  { name: "Roboto Light", family: "Roboto", w: 300, g: "wght@100..900" },
  { name: "Roboto Bold", family: "Roboto", w: 700, g: "wght@100..900" },
  { name: "Montserrat", g: "wght@100..900" }, { name: "Rubik", g: "wght@300..900" },
  { name: "Oswald", g: "wght@200..700" }, { name: "Comfortaa", g: "wght@300..700" },
  { name: "Unbounded", g: "wght@200..900" }, { name: "Playfair Display", g: "wght@400..900" },
  { name: "JetBrains Mono", g: "wght@100..800" }, { name: "Orbitron", g: "wght@400..900" },
  { name: "Lobster", g: "" }, { name: "Russo One", g: "" }, { name: "Press Start 2P", g: "" },
  // Tablo Sans: built-in fonts from the fonts folder, all Text and Display weights
  ...[["Text", "Thin", 100], ["Text", "Light", 300], ["Text", "Regular", 400], ["Text", "Regular Italic", 400],
    ["Text", "Medium", 500], ["Text", "Bold", 700], ["Display", "Thin", 100], ["Display", "Light", 300],
    ["Display", "Regular", 400], ["Display", "Regular Italic", 400], ["Display", "Bold", 700],
  ].map(([kind, style, w]) => ({
    name: `Tablo Sans ${kind} ${style}`, w, bundled: true,
  })),
  // Special Sans Digits: built-in clock font, only digits and colon, a single weight
  { name: "Special Sans Digits", w: 400, bundled: true },
];
const loadedFonts = new Set();
const missingFonts = new Set(); // selected but not installed in the system
function updateFontHints() {
  document.querySelectorAll(".font-hint").forEach(h => {
    h.style.display = missingFonts.has(getPath(S, h.dataset.path)) ? "" : "none";
  });
}
function ensureFont(name) {
  const f = FONTS.find(x => x.name === name);
  if (f && f.bundled && !loadedFonts.has(name)) {
    loadedFonts.add(name);
    // @font-face is declared in fonts/fonts.css, ask the browser to load the face
    document.fonts.load(`20px "${f.family || f.name}"`, "0").catch(() => {});
  }
  if (f && f.local && !loadedFonts.has(name)) {
    loadedFonts.add(name);
    // a separate family for each face: this way italic works too
    const face = new FontFace(name, `local("${name}"), local("${f.local}")` + (f.file ? `, url("${f.file}")` : ""), { weight: "100 900" });
    document.fonts.add(face);
    face.load().catch(() => { missingFonts.add(name); updateFontHints(); });
  }
  if (!f || f.g === undefined) return;
  name = f.family || f.name;
  if (loadedFonts.has(name)) return;
  loadedFonts.add(name);
  const l = document.createElement("link");
  l.rel = "stylesheet";
  l.href = "https://fonts.googleapis.com/css2?family=" + encodeURIComponent(name).replace(/%20/g, "+") +
           (f.g ? ":" + f.g : "") + "&display=swap";
  document.head.appendChild(l);
}
const fontInfo = n => FONTS.find(f => f.name === n) || { name: n };
const fontStack = n => `"${fontInfo(n).family || n}","Segoe UI",Arial,sans-serif`;
// for faces like "Roboto Thin" the weight is set by the font itself
const fontWeight = (n, w) => fontInfo(n).w || w;

/* =========================================================
   APPLYING SETTINGS
========================================================= */

const shadowCss = o => o.shadowOpacity > 0
  ? `${o.shadowX}px ${o.shadowY}px ${o.shadowBlur}px ${hexToRgba(o.shadowColor, o.shadowOpacity)}`
  : "none";

// Font digit proportions as fractions of the size: height, horizontal stroke thickness, baseline
const digitCache = new Map();
function digitMetrics(font, weight) {
  const key = weight + "|" + font;
  if (digitCache.has(key)) return digitCache.get(key);
  const px = 200, W = 400, H = 400, base = 300;
  const cv = document.createElement("canvas");
  cv.width = W; cv.height = H;
  const g = cv.getContext("2d", { willReadFrequently: true });
  g.font = `${weight} ${px}px ${font}`;
  const m = g.measureText("0");
  // the horizontal middle of the zero lands exactly on the column being examined
  g.fillText("0", W / 2 - (m.actualBoundingBoxRight - m.actualBoundingBoxLeft) / 2, base);
  const col = g.getImageData(W / 2, 0, 1, H).data;
  let y = 0, stroke = 0;
  while (y < H && !col[y * 4 + 3]) y++;
  for (; y < H && col[y * 4 + 3]; y++) stroke += col[y * 4 + 3] / 255;
  const res = {
    height: (m.actualBoundingBoxAscent + m.actualBoundingBoxDescent) / px,
    stroke: stroke / px,
    shift: (m.fontBoundingBoxAscent - m.fontBoundingBoxDescent) / 2 / px,
  };
  digitCache.set(key, res);
  return res;
}

// Vertical squeeze of the clock. A plain scaleY thins the horizontal strokes,
// so their thickness is restored with copies of the text shifted up and down.
function applyClockHeight() {
  const c = S.clock, time = $("#time"), text = $("#timeText");
  const h = Math.min(1, Math.max(0.5, c.height / 100));
  if (h === 1) {
    Object.assign(text.style, { transform: "", transformOrigin: "", margin: "", textShadow: "" });
    time.style.filter = "";
    return;
  }
  const m = digitMetrics(fontStack(c.font), fontWeight(c.font, c.weight));
  // for bold faces the stroke is limited to a share of the height, or the gaps in 8 and 5 merge
  const stroke = Math.min(m.stroke, Math.max(m.stroke * h, h * m.height * 0.22));
  // scale corrected for the added thickness so that the final height is exactly h
  const k = (h * m.height - stroke) / (m.height - m.stroke);
  const d = Math.max(0, (stroke - m.stroke * k) * c.size / 2 / k);
  const base = 0.55 * c.size + m.shift * c.size;
  // copies go at no more than half a pixel apart so that stroke edges are not stepped
  const n = Math.max(1, Math.ceil(d * k * 2)), copies = [];
  for (let i = 1; i <= n; i++) copies.push(`0 ${d * i / n}px 0 ${c.color}`, `0 ${-d * i / n}px 0 ${c.color}`);
  Object.assign(text.style, {
    transformOrigin: `0 ${base}px`,
    transform: `translateY(${-d * k}px) scaleY(${k})`,
    // only the height of the digits is removed, margins above and below do not change
    margin: `${-m.height * c.size * (1 - h)}px 0 0`,
    textShadow: copies.join(","),
  });
  // a real shadow by a filter outside, so that it is not squeezed together with the text
  time.style.textShadow = "none";
  time.style.filter = c.shadowOpacity > 0
    ? `drop-shadow(${c.shadowX}px ${c.shadowY}px ${c.shadowBlur / 2}px ${hexToRgba(c.shadowColor, c.shadowOpacity)})`
    : "";
}
// the web font finished loading: proportions must be measured again
document.fonts.addEventListener("loadingdone", () => { digitCache.clear(); applyClockHeight(); });

function applySettings() {
  const root = document.documentElement.style;
  const { clock: c, date: d, layout: lay, backing: bk, search: s, tiles: t, wallpaper: w } = S;

  // wallpaper
  const dim = w.dim;
  $("#dim").style.background = dim >= 0 ? `rgba(0,0,0,${dim / 100})` : `rgba(255,255,255,${-dim / 100})`;
  const bg = $("#bg");
  bg.style.filter = w.blur ? `blur(${w.blur}px)` : "none";
  bg.style.inset = w.blur ? `-${w.blur * 2}px` : "0";

  // clock
  ensureFont(c.font); ensureFont(d.font); ensureFont(s.font);
  const time = $("#time"), date = $("#date"), cw = $("#clockwrap");
  Object.assign(time.style, {
    display: c.show ? "" : "none",
    fontFamily: fontStack(c.font), fontWeight: fontWeight(c.font, c.weight), fontSize: c.size + "px",
    color: c.color, letterSpacing: c.spacing + "px", textShadow: shadowCss(c),
  });
  applyClockHeight();
  Object.assign(date.style, {
    display: d.show ? "" : "none",
    fontFamily: fontStack(d.font), fontWeight: fontWeight(d.font, d.weight), fontSize: d.size + "px",
    color: d.color, opacity: d.opacity, textShadow: shadowCss(d),
    margin: "0",
  });
  cw.classList.toggle("date-above", d.position === "above");
  cw.classList.toggle("date-right", d.position === "right");
  if (d.position === "below") date.style.marginTop = d.gap + "px";
  if (d.position === "above") date.style.marginBottom = d.gap + "px";
  if (d.position === "right") date.style.marginLeft = (d.gap + 10) + "px";
  renderWeather();
  keepWeather();

  // backing
  Object.assign(cw.style, bk.enabled ? {
    background: hexToRgba(bk.color, bk.opacity),
    backdropFilter: bk.blur ? `blur(${bk.blur}px)` : "none",
    webkitBackdropFilter: bk.blur ? `blur(${bk.blur}px)` : "none",
    borderRadius: bk.radius + "px",
    padding: `${bk.padY}px ${bk.padX}px`,
  } : { background: "none", backdropFilter: "none", webkitBackdropFilter: "none", padding: "0", borderRadius: "0" });

  const alignMap = { left: "flex-start", center: "center", right: "flex-end" };
  cw.style.alignItems = d.position === "right" ? "baseline" : alignMap[lay.align];
  $("#dateBox").style.alignItems = d.position === "right" ? "flex-start" : alignMap[lay.align];
  cw.classList.toggle("fixed", lay.anchor !== "flow");
  cw.style.top = cw.style.bottom = cw.style.left = cw.style.right = "";
  cw.style.transform = "";
  if (lay.anchor === "flow") {
    cw.style.alignSelf = alignMap[lay.align];
    cw.style.marginTop = lay.top + "px";
    cw.style.position = "relative";
    cw.style.left = lay.offsetX + "px";
    cw.style.top = lay.offsetY + "px";
  } else {
    cw.style.position = "fixed";
    cw.style.marginTop = "0";
    cw.style.alignSelf = "";
    const m = 40;
    const tr = [];
    if (lay.anchor.includes("top")) cw.style.top = m + "px";
    if (lay.anchor.includes("bottom")) cw.style.bottom = m + "px";
    if (lay.anchor.includes("left")) cw.style.left = m + "px";
    if (lay.anchor.includes("right")) cw.style.right = m + "px";
    if (lay.anchor === "center") { cw.style.top = "50%"; cw.style.left = "50%"; tr.push("translate(-50%,-50%)"); }
    tr.push(`translate(${lay.offsetX}px,${lay.offsetY}px)`);
    cw.style.transform = tr.join(" ");
  }

  // search
  const sc = $("#searchContainer"), sb = $("#search");
  sc.style.display = s.show ? "" : "none";
  sc.style.width = s.width + "px";
  sc.style.marginTop = (lay.anchor === "flow" ? s.marginTop : lay.top) + "px";
  Object.assign(sb.style, {
    height: s.height + "px", borderRadius: s.radius + "px", fontSize: s.fontSize + "px",
    fontFamily: fontStack(s.font), fontWeight: fontWeight(s.font, s.weight),
    background: hexToRgba(s.bg, s.bgOpacity), color: s.color,
    backdropFilter: s.blur ? `blur(${s.blur}px)` : "none",
    webkitBackdropFilter: s.blur ? `blur(${s.blur}px)` : "none",
  });
  sb.classList.toggle("shadow", !!s.shadow);
  sb.style.boxShadow = s.shadow ? "0 4px 18px rgba(0,0,0,.18)" : "none";
  placeholderStyle.textContent = `.search-box::placeholder{color:${hexToRgba(s.color, .5)}}`;
  renderSearchButtons();

  // tiles
  root.setProperty("--tile-w", t.width + "px");
  root.setProperty("--tile-h", t.height + "px");
  root.setProperty("--tile-gap", t.gap + "px");
  root.setProperty("--tile-r", t.radius + "px");
  root.setProperty("--label-size", t.labelSize + "px");
  root.setProperty("--fo-cols", t.folderCols);
  const links = $("#links");
  links.style.marginTop = t.marginTop + "px";
  // the row width is computed from tiles only, search does not affect it
  links.style.width = `min(${t.perRow * t.width + (t.perRow - 1) * t.gap}px, calc(100vw - 32px))`;
  links.style.alignSelf = alignMap[t.align];
  links.style.justifyContent = alignMap[t.align];
}
const placeholderStyle = document.head.appendChild(document.createElement("style"));

/* =========================================================
   WALLPAPER
========================================================= */

let wallpaperUrl = null;
async function loadWallpaper() {
  let url = "back1.jpg";
  if (S.wallpaper.custom && stored.wallpaper) url = stored.wallpaper;
  else if (S.wallpaper.custom && !stored.settings) { // not moved to the browser yet
    try {
      const blob = await idb.get("wallpaper");
      if (blob) {
        if (wallpaperUrl) URL.revokeObjectURL(wallpaperUrl);
        wallpaperUrl = URL.createObjectURL(blob);
        url = wallpaperUrl;
      }
    } catch (e) { console.warn(e); }
  }
  $("#bg").style.backgroundImage = `url("${url}")`;
  const pv = $(".wp-preview");
  if (pv) pv.style.backgroundImage = `url("${url}")`;
  // The browser colors its frame from a page snapshot: tell it when the wallpaper is ready, or after a slow load it snapshots an empty background.
  const img = new Image();
  img.src = url;
  img.decode().then(() => tell({ op: "shown" }), () => {});
}

/* =========================================================
   CLOCK
========================================================= */

function updateClock() {
  const now = new Date();
  // Without "AM" and "PM", as on a phone screen: clock fonts have digits only.
  $("#timeText").textContent = new Intl.DateTimeFormat(LANG, {
    hour: CLOCK === "h23" ? "2-digit" : "numeric", minute: "2-digit", second: S.clock.seconds ? "2-digit" : undefined, hourCycle: CLOCK,
  }).formatToParts(now).filter(p => p.type !== "dayPeriod").map(p => p.value).join("").trim();
  const fmt = {
    long:  { weekday: "long", day: "numeric", month: "long" },
    full:  { weekday: "long", day: "numeric", month: "long", year: "numeric" },
    short: { day: "numeric", month: "long" },
    num:   { day: "2-digit", month: "2-digit", year: "numeric" },
  }[S.date.format] || {};
  $("#date").textContent = now.toLocaleDateString(LANG, fmt);
}

/* =========================================================
   WEATHER (Open-Meteo.com)
   The browser asks (OpenMeteo.cs), once per half hour and only while the weather is visible. The phone has the same: MyBrowserAndroid, docs/agents/WEATHER.md.
========================================================= */

const WEATHER_KEY = "tablo.weather";
const FRESH = 30 * 60000, RETRY = 60000, TOO_OLD = 3 * 3600000;
let weather = null;          // last answer: { key, celsius, code, isDay, at }; kept in localStorage so a new tab shows it at once
let weatherAsked = { key: "", at: 0 };
let weatherFailed = false;
const cityKey = c => c ? c.lat + "," + c.lon : "";

function skyOf(code) {
  if (code <= 1) return "clear";
  if (code === 2) return "partly";
  if (code === 45 || code === 48) return "fog";
  if (code >= 51 && code <= 57) return "drizzle";
  if (code >= 61 && code <= 67 || code >= 80 && code <= 82) return "rain";
  if (code >= 71 && code <= 77 || code === 85 || code === 86) return "snow";
  if (code >= 95) return "thunder";
  return "cloudy";
}
// Weather name: on its own and inside the line "City: clear".
// l10n-keys: tablo.weather.sky.*, tablo.weather.sky_inline.*
const SKY_NAMES = {
  0: "clear", 1: "mostly_clear", 2: "partly_cloudy", 3: "overcast", 45: "fog", 48: "rime_fog", 51: "drizzle", 53: "drizzle",
  55: "drizzle", 56: "freezing_drizzle", 57: "freezing_drizzle", 61: "light_rain", 63: "rain", 65: "heavy_rain",
  66: "freezing_rain", 67: "freezing_rain", 71: "light_snow", 73: "snow", 75: "heavy_snow", 77: "snow_grains", 80: "showers",
  81: "showers", 82: "heavy_showers", 85: "snowfall", 86: "snowfall", 95: "thunderstorm", 97: "thunderstorm",
  96: "thunderstorm_hail", 99: "thunderstorm_hail",
};
const skyText = code => T("tablo.weather.sky." + (SKY_NAMES[code] || "cloudy"));
const skyInline = code => T("tablo.weather.sky_inline." + (SKY_NAMES[code] || "cloudy"));
function degrees(celsius, unit) {
  const n = Math.round(unit === "f" ? celsius * 9 / 5 + 32 : celsius);
  return (n > 0 ? "+" + n : n < 0 ? "\u2212" + -n : "0") + (unit === "f" ? " °F" : " °C");
}

const CLOUD = "M17.5 19H9a7 7 0 1 1 6.71-9h1.79a4.5 4.5 0 1 1 0 9Z";
const MOON = "M20.985 12.486a9 9 0 1 1-9.473-9.472c.405-.022.617.46.402.803a6 6 0 0 0 8.268 8.268c.344-.215.825-.004.803.401";
// Lucide lines, drawn in the date color
const RAINY = "M4 14.899A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 2.5 8.242";
const SKY_LINES = {
  clear: ["M8 12a4 4 0 1 0 8 0a4 4 0 1 0-8 0M12 2v2M12 20v2M4.93 4.93l1.41 1.41M17.66 17.66l1.41 1.41M2 12h2M20 12h2M6.34 17.66l-1.41 1.41M19.07 4.93l-1.41 1.41", MOON],
  partly: ["M12 2v2M4.93 4.93l1.41 1.41M20 12h2M19.07 4.93l-1.41 1.41M15.947 12.65a4 4 0 0 0-5.925-4.128M13 22H7a5 5 0 1 1 4.9-6H13a3 3 0 0 1 0 6Z",
    "M13 16a3 3 0 0 1 0 6H7a5 5 0 1 1 4.9-6zM18.376 14.512a6 6 0 0 0 3.461-4.127c.148-.625-.659-.97-1.248-.714a4 4 0 0 1-5.259-5.26c.255-.589-.09-1.395-.716-1.248a6 6 0 0 0-4.594 5.36"],
  cloudy: [CLOUD], fog: [RAINY + "M16 17H7M17 21H9"],
  drizzle: [RAINY + "M8 19v1M8 14v1M16 19v1M16 14v1M12 21v1M12 16v1"], rain: [RAINY + "M16 14v6M8 14v6M12 16v6"],
  snow: [RAINY + "M8 15h.01M8 19h.01M12 17h.01M12 21h.01M16 15h.01M16 19h.01"],
  thunder: ["M6 16.326A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 .5 8.973M13 12l-3 5h4l-3 5"],
};
let iconCount = 0;
function weatherIcon(sky, isDay, colored) {
  const open = '<svg viewBox="0 0 24 24" aria-hidden="true" ';
  if (!colored) {
    const [day, night] = SKY_LINES[sky];
    return open + `fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="${isDay ? day : night || day}"/></svg>`;
  }
  const id = "sky" + ++iconCount;
  const gradient = (name, a, b) => `<linearGradient id="${id + name}" gradientUnits="userSpaceOnUse" x1="0" y1="5" x2="0" y2="19"><stop stop-color="${a}"/><stop offset="1" stop-color="${b}"/></linearGradient>`;
  const cloud = (name, x, y, k) => `<path transform="translate(${x} ${y}) scale(${k})" fill="url(#${id + name})" d="${CLOUD}"/>`;
  const line = (color, x, y, x2, y2) => `<path stroke="${color}" stroke-width="1.8" stroke-linecap="round" d="M${x} ${y}L${x2} ${y2}"/>`;
  const light = (x, y, k) => {
    let s = `<g transform="translate(${x - 12 * k} ${y - 12 * k}) scale(${k})">`;
    if (!isDay) return s + `<path fill="#f3ce6b" d="${MOON}"/></g>`;
    s += '<circle cx="12" cy="12" r="5" fill="#ffb81c"/>';
    for (let i = 0; i < 8; i++) {
      const dx = Math.cos(i * Math.PI / 4), dy = Math.sin(i * Math.PI / 4);
      s += line("#ffb81c", ...[12 + dx * 7.8, 12 + dy * 7.8, 12 + dx * 10.3, 12 + dy * 10.3].map(v => v.toFixed(2)));
    }
    return s + "</g>";
  };
  const draw = {
    clear: () => light(12, 12, 1),
    partly: () => light(15.5, 8.5, .72) + cloud("a", 0, 5.2, .82),
    cloudy: () => cloud("b", 8.5, 1, .62) + cloud("a", 0, 3, .88),
    fog: () => cloud("a", 1.5, -2.5, .86) + line("#a9bacd", 4, 17.5, 20, 17.5) + line("#a9bacd", 7, 21, 17, 21),
    drizzle: () => cloud("a", 1.5, -2.5, .86) + [8, 12.5, 17].map(x => line("#3fa2f7", x, 17.5, x - .6, 19.3)).join(""),
    rain: () => cloud("b", 1.5, -2.5, .86) + [8, 12.5, 17].map((x, i) => line("#3fa2f7", x, 17, x - 1.4, i === 1 ? 22.5 : 21)).join(""),
    snow: () => cloud("a", 1.5, -2.5, .86) + [[7.5, 17.8], [12, 19], [16.5, 17.8], [9.5, 22], [14.5, 22]].map(([x, y]) => `<circle cx="${x}" cy="${y}" r="1.15" fill="#8ccbfa"/>`).join(""),
    thunder: () => cloud("b", 1.5, -2.5, .86) + '<path fill="#ffb81c" d="M13.2 12.5L8.8 18h3l-1.3 5 5-6.3h-3.1l1.9-4.2Z"/>',
  };
  return open + "><defs>" + gradient("a", "#e6edf5", "#a9bacd") + gradient("b", "#b4c1d0", "#7d8da1") + "</defs>" + draw[sky]() + "</svg>";
}

/** Weather of the chosen city; null if unknown or too old. */
function knownWeather() {
  const age = weather ? Date.now() - weather.at : -1;
  return S.weather.city && weather && weather.key === cityKey(S.weather.city) && age >= 0 && age <= TOO_OLD ? weather : null;
}
function fillWeather(box, w) {
  box.innerHTML = weatherIcon(skyOf(w.code), w.isDay, S.weather.icon === "color");
  box.prepend(el("span", null, degrees(w.celsius, S.weather.unit)));
}

/** What opens on clicking the weather. */
function weatherPage() {
  const { site, siteUrl, city } = S.weather;
  if (site === "other") try {
    const u = new URL(normUrl(siteUrl));
    if (/^https?:$/.test(u.protocol) && u.hostname.includes(".")) return u.href;
  } catch {}
  if (site === "gismeteo") return "https://www.gismeteo.ru/weather-sankt-peterburg-4079/";
  if (site === "weathercom") return "https://weather.com/" + (city ? `weather/today/l/${city.lat.toFixed(2)},${city.lon.toFixed(2)}` : "");
  // and when there is no own address yet
  return "https://yandex.ru/pogoda/" + (city ? `?lat=${city.lat.toFixed(2)}&lon=${city.lon.toFixed(2)}` : "");
}

function renderWeather() {
  const { clock: c, date: d, layout: lay, weather: o } = S;
  const box = $("#weather"), w = o.show ? knownWeather() : null;
  box.style.display = w ? "flex" : "none";
  $("#clockwrap").style.display = c.show || d.show || w ? "" : "none";
  if (w) {
    fillWeather(box, w);
    box.href = weatherPage();
    box.title = T("tablo.weather.tip", { city: o.city.name, sky: skyInline(w.code) });
    const size = d.size * 1.26 * o.scale / 100, top = Math.round(d.size * .5), height = Math.round(size * 1.35);
    // Free space between the date and what is below: while the weather fits into it, search and tiles do not move.
    const free = (S.search.show ? S.search.marginTop : S.tiles.marginTop) - lay.offsetY - 16;
    const inFree = lay.anchor === "flow" && d.position === "below" && !S.backing.enabled ? Math.min(top + height, Math.max(0, free)) : 0;
    Object.assign(box.style, {
      height: height + "px", marginTop: top + "px", marginBottom: -inFree + "px", marginLeft: d.position === "right" ? (d.gap + 10) + "px" : "0",
      fontFamily: fontStack(d.font), fontWeight: fontWeight(d.font, d.weight), fontSize: size + "px",
      color: d.color, opacity: d.opacity, textShadow: shadowCss(d),
    });
    $("svg", box).style.filter = d.shadowOpacity > 0 ? `drop-shadow(${d.shadowX / 2}px ${d.shadowY / 2}px ${d.shadowBlur / 2}px ${hexToRgba(d.shadowColor, d.shadowOpacity * .6)})` : "";
  }
  renderWeatherCard();
}

/** City, its weather and description go to settings, so that one can see whether it is the right city. */
function renderWeatherCard() {
  const card = $(".wt-card", settingsEl);
  if (!card) return;
  const city = S.weather.city, w = knownWeather();
  card.innerHTML = "";
  if (!city) { card.append(el("small", null, T("tablo.weather.no_city"))); return; }
  card.append(el("b", null, city.name), el("small", null, city.region));
  if (w) {
    const line = el("div", "weather");
    fillWeather(line, w);
    line.style.fontSize = 26 * S.weather.scale / 100 + "px";
    card.append(line, el("div", null, skyText(w.code)),
      el("small", null, T("tablo.weather.received_at", { time: new Date(w.at).toLocaleTimeString(LANG, { hour: "2-digit", minute: "2-digit", hourCycle: CLOCK }) })));
  } else if (weatherFailed) {
    const again = el("button", "btn", T("tablo.weather.retry"));
    again.onclick = () => { weatherAsked.at = 0; weatherFailed = false; renderWeatherCard(); keepWeather(); };
    const r = el("div", "btn-row"); r.append(again);
    card.append(el("div", "wt-note", T("tablo.weather.failed")), r);
  } else card.append(el("div", "wt-note", T("tablo.weather.loading")));
}

/** Ask for the weather if it is time. */
function keepWeather() {
  const city = S.weather.city, key = cityKey(city), now = Date.now();
  if (!city || document.hidden || !(S.weather.show || curTab === "weather" && settingsEl.classList.contains("open"))) return;
  const before = weather;
  try { // another tab may have got it
    const w = JSON.parse(localStorage.getItem(WEATHER_KEY));
    if (w && w.key === key && !(weather && weather.key === key && weather.at >= w.at)) weather = w;
  } catch {}
  if (weather !== before) renderWeather();
  if (weather && weather.key === key && weather.at <= now && now - weather.at < FRESH) return;
  if (weatherAsked.key === key && now - weatherAsked.at < RETRY) return;
  weatherAsked = { key, at: now };
  tell({ op: "weather", key, lat: city.lat, lon: city.lon });
}
function takeWeather(m) {
  if (m.key !== cityKey(S.weather.city)) return; // the city has already been changed
  weatherFailed = !m.weather;
  if (m.weather) {
    weather = { key: m.key, ...m.weather };
    try { localStorage.setItem(WEATHER_KEY, JSON.stringify(weather)); } catch {}
  }
  renderWeather();
}
setInterval(() => { renderWeather(); keepWeather(); }, 60000);
document.addEventListener("visibilitychange", () => { if (!document.hidden) { renderWeather(); keepWeather(); } });

let citySearched = "", cityTimer;
function searchCity(name) {
  citySearched = name.trim();
  clearTimeout(cityTimer);
  const box = $(".wt-found", settingsEl);
  if (citySearched.length < 2) { box.innerHTML = ""; return; } // one letter finds nothing
  cityTimer = setTimeout(() => tell({ op: "cities", q: citySearched }), 400);
}
function showCities(m) {
  const box = $(".wt-found", settingsEl);
  if (!box || m.q !== citySearched) return;
  box.innerHTML = "";
  if (!m.list) box.append(el("div", "wt-note", T("tablo.weather.city_search_failed")));
  else if (!m.list.length) box.append(el("div", "wt-note", T("tablo.weather.city_not_found")));
  else for (const c of m.list) {
    const b = el("button", null, c.name);
    b.append(el("small", null, c.region));
    b.onclick = () => {
      S.weather.city = c;
      weatherFailed = false;
      $(".wt-search", settingsEl).value = "";
      searchCity("");
      applySettings(); save();
    };
    box.append(b);
  }
}

/* =========================================================
   TILES
========================================================= */

function linkView(item) {
  const b = brandFor(item.url) || {};
  const bg = item.bg || b.bg || "#ffffff";
  const bgc = item.bg || b.bgc || (bg.startsWith("#") ? bg : "#ffffff");
  const fg = item.fg || b.fg || (isLight(bgc) ? "#222222" : "#ffffff");
  const label = item.label === "show" ? true : item.label === "hide" ? false : b.label !== false;
  return { b, bg, bgc, fg, label };
}

// logo scale in %, 100 is standard; the old logoH of a custom picture (base 50) is converted
function logoScale(item) {
  if (item.logoScale) return item.logoScale;
  if (item.logoMode === "custom" && item.logoH) return Math.round(item.logoH * 2);
  return 100;
}

function faceEl(item, mini = false) {
  const { b, bg, fg, label } = linkView(item);
  const face = el("div", "face");
  face.style.background = bg;
  face.style.color = fg;
  const main = el("div", "face-main");
  face.appendChild(main);
  const showLabel = !mini && label;
  face.classList.toggle("has-label", showLabel);

  const mode = item.logoMode || "auto";
  const k = logoScale(item) / 100;
  const logoImg = (src, h) => {
    const img = el("img", "logo");
    img.src = src;
    img.style.height = h * k + "cqh";
    img.style.maxWidth = 80 * k + "%";
    main.appendChild(img);
  };
  if (mode === "custom" && item.logoData) {
    logoImg(item.logoData, 50);
  } else if (mode === "auto" && b.logo) {
    logoImg(b.logo, b.logoH);
  } else if (mode === "auto" && b.word) {
    const w = el("span", "word");
    w.style.fontFamily = b.wf;
    w.style.fontWeight = b.ww;
    w.style.fontSize = b.ws * k + "cqh";
    if (b.ls) w.style.letterSpacing = b.ls;
    if (b.wi) w.style.fontStyle = "italic";
    for (const [txt, col] of b.word) {
      const p = el("span", null, txt);
      if (col) p.style.color = col;
      w.appendChild(p);
    }
    main.appendChild(w);
  } else {
    const ic = mode === "letter" ? letterEl(item) : favEl(item);
    ic.style.width = ic.style.height = 42 * k + "cqh";
    ic.style.fontSize = 22 * k + "cqh";
    main.appendChild(ic);
  }

  if (showLabel) {
    const lb = el("div", "face-label");
    lb.appendChild(el("span", null, item.title || hostOf(item.url)));
    face.appendChild(lb);
  }
  return face;
}

function letterEl(item) {
  const d = el("div", "letter", ((item.title || hostOf(item.url) || "?").trim()[0] || "?").toUpperCase());
  let hsh = 0;
  for (const ch of hostOf(item.url) || item.title || "") hsh = (hsh * 31 + ch.charCodeAt(0)) | 0;
  d.style.background = `hsl(${Math.abs(hsh) % 360},55%,50%)`;
  return d;
}

function favEl(item) {
  const host = hostOf(item.url);
  const url = normUrl(item.url);
  const srcs = [
    item.iconUrl,
    `https://favicon.yandex.net/favicon/v2/${encodeURIComponent(url)}?size=120&stub=1`,
    `https://www.google.com/s2/favicons?domain=${encodeURIComponent(host)}&sz=128`,
  ].filter(Boolean);
  const img = el("img", "fav");
  img.alt = "";
  let i = 0;
  const next = () => {
    if (i >= srcs.length) {
      const l = letterEl(item);
      l.style.cssText += ";" + img.style.cssText;
      img.replaceWith(l);
      return;
    }
    img.src = srcs[i++];
  };
  img.onerror = next;
  img.onload = () => { if (img.naturalWidth <= 2) next(); };
  next();
  return img;
}

function linkTile(item) {
  const a = el("a", "tile link");
  a.href = normUrl(item.url);
  a.dataset.id = item.id;
  a.title = item.title + "\n" + item.url;
  a.appendChild(faceEl(item));
  a.addEventListener("contextmenu", e => {
    e.preventDefault();
    showPopover(e, [
      [T("tablo.menu.open_in_new_tab"), () => window.open(a.href, "_blank", "noopener")],
      [T("tablo.menu.edit"), () => openLinkDialog(item.id)],
    ]);
  });
  bindDrag(a, item.id);
  return a;
}

function folderTile(f) {
  const d = el("div", "tile folder");
  d.dataset.id = f.id;
  d.title = f.title || T("tablo.folder.name");
  d.tabIndex = 0;
  d.style.background = `rgba(255,255,255,${S.tiles.folderOpacity})`;
  const g = el("div", "folder-grid");
  f.items.slice(0, 4).forEach(it => {
    const m = el("div", "mini");
    m.appendChild(faceEl(it, true));
    g.appendChild(m);
  });
  d.appendChild(g);
  d.addEventListener("click", () => openFolder(f.id));
  d.addEventListener("keydown", e => { if (e.key === "Enter") openFolder(f.id); });
  d.addEventListener("contextmenu", e => { e.preventDefault(); showFolderMenu(f.id, e); });
  bindDrag(d, f.id);
  return d;
}

function renderMain() {
  const box = $("#links");
  box.innerHTML = "";
  for (const it of S.items) box.appendChild(it.type === "folder" ? folderTile(it) : linkTile(it));
  if (openFolderId) {
    const t = box.querySelector(`[data-id="${openFolderId}"]`);
    if (t) t.style.opacity = "0";
  }
  renderBookmarkList();
}

function rerender() { renderMain(); if (openFolderId) renderFolderGrid(); save(); }

/* =========================================================
   BOOKMARK MODEL
========================================================= */

function locate(id) {
  for (let i = 0; i < S.items.length; i++) {
    const it = S.items[i];
    if (it.id === id) return { item: it, list: S.items, index: i, folder: null };
    if (it.type === "folder") {
      const j = it.items.findIndex(x => x.id === id);
      if (j >= 0) return { item: it.items[j], list: it.items, index: j, folder: it };
    }
  }
  return null;
}
const folders = () => S.items.filter(x => x.type === "folder");

/* =========================================================
   DRAG & DROP
========================================================= */

let drag = null;

function bindDrag(node, id) {
  node.draggable = true;
  node.addEventListener("dragstart", e => {
    drag = { id };
    e.dataTransfer.effectAllowed = "move";
    e.dataTransfer.setData("text/x-tablo", id);
    requestAnimationFrame(() => node.classList.add("dragging"));
  });
  node.addEventListener("dragend", () => {
    drag = null;
    node.classList.remove("dragging");
    clearMarks();
  });
}

function clearMarks() {
  document.querySelectorAll(".drop-before,.drop-after,.drop-into")
    .forEach(n => n.classList.remove("drop-before", "drop-after", "drop-into"));
}

function dropTarget(e, container) {
  const tiles = [...container.querySelectorAll(":scope > .tile[data-id]")];
  if (!tiles.length) return null;
  let t = e.target.closest && e.target.closest(".tile[data-id]");
  if (!t || t.parentElement !== container) {
    let best = null, bd = Infinity;
    for (const n of tiles) {
      const r = n.getBoundingClientRect();
      const dx = e.clientX - (r.left + r.width / 2), dy = e.clientY - (r.top + r.height / 2);
      const dd = dx * dx + dy * dy * 4;
      if (dd < bd) { bd = dd; best = n; }
    }
    t = best;
  }
  if (!t || t.dataset.id === drag.id) return null;
  const r = t.getBoundingClientRect();
  const rx = (e.clientX - r.left) / r.width;
  const draggedIsLink = locate(drag.id)?.item.type === "link";
  if (t.classList.contains("folder") && draggedIsLink && rx > 0.25 && rx < 0.75) return { node: t, into: t.dataset.id };
  return { node: t, id: t.dataset.id, after: rx >= 0.5 };
}

function bindDropZone(container, getList) {
  container.addEventListener("dragover", e => {
    if (!drag) return;
    e.preventDefault();
    e.stopPropagation();
    e.dataTransfer.dropEffect = "move";
    clearMarks();
    const t = dropTarget(e, container);
    if (!t) return;
    t.node.classList.add(t.into ? "drop-into" : t.after ? "drop-after" : "drop-before");
  });
  container.addEventListener("drop", e => {
    if (!drag) return;
    e.preventDefault();
    e.stopPropagation();
    const t = dropTarget(e, container);
    clearMarks();
    if (t) moveItem(drag.id, getList(), t);
    else if (getList() !== locate(drag.id)?.list) moveItem(drag.id, getList(), null);
  });
}

function moveItem(id, destList, target) {
  const src = locate(id);
  if (!src) return;
  if (target && target.into) {
    const f = locate(target.into).item;
    if (src.item.type !== "link" || f === src.folder) return;
    src.list.splice(src.index, 1);
    f.items.push(src.item);
  } else {
    if (src.item.type === "folder" && destList !== S.items) return;
    src.list.splice(src.index, 1);
    let idx = destList.length;
    if (target) {
      idx = destList.findIndex(x => x.id === target.id);
      if (idx < 0) idx = destList.length; else if (target.after) idx++;
    }
    destList.splice(idx, 0, src.item);
  }
  rerender();
}

/* =========================================================
   FOLDER (animated overlay)
========================================================= */

const fo = $("#folderOverlay");
const foPanel = $(".fo-panel", fo);
const foGrid = $(".fo-grid", fo);
const foTitle = $(".fo-title", fo);
let openFolderId = null;
let foAnimating = false;
let foFinish = null; // the folder is closing: bring it to the end at once

// onfinish does not arrive in a background tab, a timer covers it
function onDone(anim, ms, fn) {
  let done = false;
  const run = () => { if (!done) { done = true; fn(); } };
  anim.onfinish = anim.oncancel = run;
  setTimeout(run, ms);
}

function renderFolderGrid() {
  const f = locate(openFolderId)?.item;
  if (!f) { closeFolder(true); return; }
  foGrid.innerHTML = "";
  f.items.forEach(it => foGrid.appendChild(linkTile(it)));
  const cols = Math.max(1, Math.min(S.tiles.folderCols, f.items.length));
  foGrid.style.setProperty("--fo-cols", cols);
}

/* ---------- folder animation ---------- */

function tileTransform(tr, pr) {
  return `translate(${tr.left - pr.left}px,${tr.top - pr.top}px) scale(${tr.width / pr.width},${tr.height / pr.height})`;
}

// frames "hidden → visible"; played backwards on closing
function panelFrames(type, tr, pr) {
  const r0 = S.tiles.radius + "px";
  switch (type) {
    case "zoom":
      if (!tr) return panelFrames("pop");
      return [
        { transformOrigin: "0 0", borderRadius: r0, transform: tileTransform(tr, pr), opacity: 0 },
        { transformOrigin: "0 0", opacity: 1, offset: 0.25 },
        { transformOrigin: "0 0", borderRadius: "26px", transform: "none", opacity: 1 },
      ];
    case "pop":
      return [
        { transform: "scale(.4)", opacity: 0 },
        { transform: "scale(1.04)", opacity: 1, offset: 0.65 },
        { transform: "scale(.99)", offset: 0.85 },
        { transform: "none", opacity: 1 },
      ];
    case "fade":
      return [{ transform: "scale(.97)", opacity: 0 }, { transform: "none", opacity: 1 }];
    case "slide":
      return [{ transform: "translateY(90px)", opacity: 0 }, { transform: "none", opacity: 1 }];
    case "drop":
      return [
        { transform: "translateY(-120px)", opacity: 0 },
        { transform: "translateY(8px)", opacity: 1, offset: 0.7 },
        { transform: "none", opacity: 1 },
      ];
    case "flip":
      return [
        { transformOrigin: "50% 0", transform: "perspective(1400px) rotateX(-75deg)", opacity: 0 },
        { transformOrigin: "50% 0", transform: "perspective(1400px) rotateX(0deg)", opacity: 1 },
      ];
    case "blur":
      return [
        { transform: "scale(1.08)", filter: "blur(24px)", opacity: 0 },
        { transform: "none", filter: "blur(0)", opacity: 1 },
      ];
  }
  return null;
}

const OPEN_EASE = { zoom: "cubic-bezier(.2,.9,.25,1.03)", pop: "cubic-bezier(.3,.7,.4,1)", drop: "cubic-bezier(.3,.7,.4,1)" };

function openFolder(id) {
  if (foAnimating || openFolderId) return;
  const f = locate(id)?.item;
  if (!f) return;
  openFolderId = id;
  foTitle.value = f.title || "";
  renderFolderGrid();
  fo.classList.add("open");

  const A = S.anim;
  const dur = A.duration;
  const tile = $(`#links [data-id="${id}"]`);
  if (tile) tile.style.opacity = "0";
  if (A.type === "none" || dur <= 0) return;

  const pr = foPanel.getBoundingClientRect();
  const tr = tile ? tile.getBoundingClientRect() : null;
  $(".fo-backdrop", fo).animate([{ opacity: 0 }, { opacity: 1 }], { duration: dur * 0.8, easing: "ease-out" });
  const frames = panelFrames(A.type, tr, pr);
  foAnimating = true;
  const a = foPanel.animate(frames, { duration: dur, easing: OPEN_EASE[A.type] || "cubic-bezier(.2,.8,.3,1)" });
  onDone(a, dur + 80, () => { foAnimating = false; });

  if (A.stagger) {
    $(".fo-head", fo).animate([{ opacity: 0 }, { opacity: 1 }], { duration: dur * 0.7, delay: dur * 0.3, fill: "backwards" });
    [...foGrid.children].forEach((c, i) => {
      c.animate([
        { opacity: 0, transform: "translateY(14px) scale(.9)" },
        { opacity: 1, transform: "none" },
      ], { duration: dur * 0.8, delay: dur * 0.3 + i * dur * 0.06, easing: "cubic-bezier(.2,.9,.3,1.2)", fill: "backwards" });
    });
  }
}

function closeFolder(instant = false) {
  if (!openFolderId || foAnimating) return;
  const id = openFolderId;
  const tile = $(`#links [data-id="${id}"]`);
  const A = S.anim;
  const dur = Math.round(A.duration * 0.85);
  const finish = () => {
    if (foFinish !== finish) return;
    foFinish = null;
    fo.getAnimations({ subtree: true }).forEach(x => x.cancel());
    fo.classList.remove("open");
    openFolderId = null;
    foAnimating = false;
    if (tile) tile.style.opacity = "";
  };
  foFinish = finish;
  if (instant || A.type === "none" || dur <= 0) { finish(); return; }

  foAnimating = true;
  const pr = foPanel.getBoundingClientRect();
  const tr = tile ? tile.getBoundingClientRect() : null;
  const frames = panelFrames(A.type, tr, pr).slice().reverse()
    .map(k => ("offset" in k ? { ...k, offset: 1 - k.offset } : k));
  // contents stay visible and shrink together with the folder
  $(".fo-backdrop", fo).animate([{ opacity: 1 }, { opacity: 0 }], { duration: dur, easing: "ease-in", fill: "forwards" });
  const a = foPanel.animate(frames, { duration: dur, easing: "cubic-bezier(.4,0,.25,1)", fill: "forwards" });
  // the folder tile fades in while the panel "sits" into it
  if (tile) {
    tile.style.opacity = "";
    tile.animate([{ opacity: 0 }, { opacity: 0, offset: A.type === "zoom" ? 0.55 : 0.3 }, { opacity: 1 }],
      { duration: dur, easing: "ease-out" });
  }
  onDone(a, dur + 80, finish);
}

$(".fo-backdrop", fo).addEventListener("click", () => closeFolder());
$(".fo-close", fo).addEventListener("click", () => closeFolder());
$(".fo-menu-btn", fo).addEventListener("click", e => showFolderMenu(openFolderId, e.currentTarget));
foTitle.addEventListener("input", () => {
  const f = locate(openFolderId)?.item;
  if (f) { f.title = foTitle.value; save(); renderBookmarkList(); }
});
foTitle.addEventListener("keydown", e => { if (e.key === "Enter") foTitle.blur(); });

// A site was opened from the folder (left button or Enter): it collapses; the navigation does not wait. With Ctrl and other keys,
// as with the middle button (it does not get here), several sites are opened in a row, and the folder stays.
foGrid.addEventListener("click", e => {
  if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey || !e.target.closest(".tile.link")) return;
  if (foAnimating && !foFinish) { foAnimating = false; closeFolder(true); } // the folder is still opening
  else closeFolder();
});
// The page was hidden or left: its animation freezes and would finish playing on return.
window.addEventListener("pagehide", () => foFinish?.());
document.addEventListener("visibilitychange", () => { if (document.hidden) foFinish?.(); });

// dragging inside the folder and out of it
bindDropZone(foGrid, () => locate(openFolderId).item.items);
fo.addEventListener("dragover", e => {
  if (!drag || foPanel.contains(e.target)) return;
  e.preventDefault();
  clearMarks();
});
fo.addEventListener("drop", e => {
  if (!drag || foPanel.contains(e.target)) return;
  e.preventDefault();
  moveItem(drag.id, S.items, null);
});
bindDropZone($("#links"), () => S.items);

function showFolderMenu(id, anchor) {
  const f = locate(id)?.item;
  if (!f) return;
  showPopover(anchor, [
    [T("tablo.menu.open"), () => openFolder(id), !!openFolderId],
    [T("tablo.menu.edit_folder"), () => openFolderDialog(id)],
    [T("tablo.menu.ungroup"), () => ungroupFolder(id)],
    [T("tablo.menu.delete_folder"), () => deleteFolder(id), false, "danger"],
  ].filter(x => !x[2]));
}

function ungroupFolder(id) {
  const loc = locate(id);
  if (!loc) return;
  S.items.splice(loc.index, 1, ...loc.item.items);
  if (openFolderId === id) closeFolder(true);
  rerender();
}
function deleteFolder(id) {
  const loc = locate(id);
  if (!loc) return;
  if (loc.item.items.length && !confirm(T("tablo.delete_folder_question", { title: loc.item.title || T("tablo.untitled"), count: loc.item.items.length }))) return;
  S.items.splice(loc.index, 1);
  if (openFolderId === id) closeFolder(true);
  rerender();
}

/* =========================================================
   POPOVER
========================================================= */

const pop = $("#popover");
function showPopover(anchor, items) {
  pop.innerHTML = "";
  for (const [label, fn, , cls] of items) {
    const b = el("button", cls || "", label);
    b.addEventListener("click", e => { e.stopPropagation(); hidePopover(); fn(); });
    pop.appendChild(b);
  }
  pop.classList.add("open");
  let x, y;
  if (anchor instanceof Event) { x = anchor.clientX; y = anchor.clientY; }
  else { const r = anchor.getBoundingClientRect(); x = r.left; y = r.bottom + 6; }
  const pr = pop.getBoundingClientRect();
  x = Math.min(x, innerWidth - pr.width - 8);
  if (y + pr.height > innerHeight - 8) y = Math.max(8, y - pr.height - 40);
  pop.style.left = x + "px";
  pop.style.top = y + "px";
}
function hidePopover() { pop.classList.remove("open"); }
document.addEventListener("mousedown", e => { if (!pop.contains(e.target)) hidePopover(); });

/* =========================================================
   DIALOGS: site / folder
========================================================= */

const dlg = $("#dialog");
const dlgBox = $(".dlg-box", dlg);
function openDialog(build) {
  dlgBox.innerHTML = "";
  build(dlgBox);
  dlg.classList.add("open");
  const first = dlgBox.querySelector("input[type=text]");
  if (first) setTimeout(() => first.focus(), 50);
}
function closeDialog() {
  dlg.classList.remove("open"); dlgBox.innerHTML = "";
  setTimeout(() => { if (waiting) takeData(waiting); }); // after save(), if the edit was saved
}
$(".dlg-backdrop", dlg).addEventListener("click", closeDialog);

function row(label, ...ctls) {
  const r = el("div", "st-row");
  r.appendChild(el("label", null, label));
  const c = el("div", "ctl");
  ctls.forEach(x => c.appendChild(x));
  r.appendChild(c);
  return r;
}
function textInput(v, ph) {
  const i = el("input"); i.type = "text"; i.value = v || ""; i.placeholder = ph || ""; return i;
}
function selectInput(opts, v) {
  const s = el("select");
  for (const [val, lab] of opts) {
    const o = el("option", null, lab); o.value = val; if (val === v) o.selected = true; s.appendChild(o);
  }
  return s;
}
function colorInput(v) { const i = el("input"); i.type = "color"; i.value = v || "#ffffff"; return i; }
function switchInput(v) {
  const l = el("label", "switch");
  const i = el("input"); i.type = "checkbox"; i.checked = !!v;
  l.appendChild(i); l.appendChild(el("span"));
  l.input = i;
  return l;
}
function rangeInput(v, min, max, step = 1, unit = "") {
  const wrap = el("div", "ctl");
  const i = el("input"); i.type = "range"; i.min = min; i.max = max; i.step = step; i.value = v;
  const val = el("span", "val", v + unit);
  i.addEventListener("input", () => { val.textContent = i.value + unit; });
  wrap.append(i, val);
  wrap.input = i;
  return wrap;
}

function readImageFile(maxSize) {
  return new Promise(res => {
    const fi = $("#fileInput");
    fi.value = "";
    fi.onchange = () => {
      const f = fi.files[0];
      if (!f) return res(null);
      if (!maxSize) return res(f);
      const img = new Image();
      img.onload = () => {
        const k = Math.min(1, maxSize / Math.max(img.width, img.height));
        const c = document.createElement("canvas");
        c.width = Math.round(img.width * k); c.height = Math.round(img.height * k);
        c.getContext("2d").drawImage(img, 0, 0, c.width, c.height);
        URL.revokeObjectURL(img.src);
        res(c.toDataURL("image/png"));
      };
      img.onerror = () => res(null);
      img.src = URL.createObjectURL(f);
    };
    fi.click();
  });
}

function openLinkDialog(id, folderId) {
  const loc = id ? locate(id) : null;
  const orig = loc ? loc.item : null;
  const it = orig ? clone(orig) : { type: "link", id: uid(), title: "", url: "" };
  const curFolder = loc ? (loc.folder ? loc.folder.id : "") : (folderId || "");

  openDialog(box => {
    box.appendChild(el("h3", null, orig ? T("tablo.link.edit_title") : T("tablo.link.new_title")));
    const pv = el("div", "dlg-preview");
    box.appendChild(pv);

    const fTitle = textInput(it.title, T("tablo.name"));
    const fUrl = textInput(it.url, "https://example.com");
    const fFolder = selectInput([["", T("tablo.link.no_folder")], ...folders().map(f => [f.id, f.title || T("tablo.untitled")])], curFolder);
    const fLogo = selectInput([["auto", T("tablo.link.logo_auto")], ["favicon", T("tablo.link.logo_favicon")],
      ["letter", T("tablo.link.logo_letter")], ["custom", T("tablo.link.logo_custom")]], it.logoMode || "auto");
    const upBtn = el("button", "btn", T("tablo.link.upload"));
    const fIcon = textInput(it.iconUrl, T("tablo.link.icon_url"));
    const fLogoH = rangeInput(logoScale(it), 20, 300, 5, "%");
    const autoBg = switchInput(!it.bg), fBg = colorInput(it.bg || linkView(it).bgc);
    const autoFg = switchInput(!it.fg), fFg = colorInput(it.fg || linkView(it).fg);
    const fLabel = selectInput([["auto", T("tablo.link.label_auto")], ["show", T("tablo.link.label_show")], ["hide", T("tablo.link.label_hide")]], it.label || "auto");

    box.append(
      row(T("tablo.name"), fTitle), row(T("tablo.link.address"), fUrl), row(T("tablo.folder.name"), fFolder),
      row(T("tablo.link.logo"), fLogo, upBtn), row(T("tablo.link.logo_size"), fLogoH), row(T("tablo.link.icon"), fIcon),
      row(T("tablo.link.background_auto"), autoBg, fBg), row(T("tablo.link.text_auto"), autoFg, fFg), row(T("tablo.link.label"), fLabel),
    );

    const sync = () => {
      it.title = fTitle.value.trim();
      it.url = fUrl.value.trim();
      it.logoMode = fLogo.value;
      it.iconUrl = fIcon.value.trim() || undefined;
      it.logoScale = +fLogoH.input.value === 100 ? undefined : +fLogoH.input.value;
      delete it.logoH;
      it.bg = autoBg.input.checked ? undefined : fBg.value;
      it.fg = autoFg.input.checked ? undefined : fFg.value;
      it.label = fLabel.value === "auto" ? undefined : fLabel.value;
      fBg.disabled = autoBg.input.checked;
      fFg.disabled = autoFg.input.checked;
      if (autoBg.input.checked) fBg.value = linkView(it).bgc;
      if (autoFg.input.checked) fFg.value = linkView(it).fg;
      upBtn.style.display = it.logoMode === "custom" ? "" : "none";
      fIcon.closest(".st-row").style.display = it.logoMode === "favicon" || it.logoMode === "auto" ? "" : "none";
      pv.innerHTML = "";
      const t = el("div", "tile");
      t.appendChild(faceEl(it));
      pv.appendChild(t);
    };
    let urlTimer;
    fUrl.addEventListener("input", () => { clearTimeout(urlTimer); urlTimer = setTimeout(sync, 400); });
    [fTitle, fIcon].forEach(x => x.addEventListener("input", sync));
    [fLogo, fBg, fFg, fLabel, autoBg.input, autoFg.input, fLogoH.input].forEach(x => x.addEventListener("input", sync));
    [fLogo, fLabel].forEach(x => x.addEventListener("change", sync));
    upBtn.addEventListener("click", async () => {
      const data = await readImageFile(512);
      if (data) { it.logoData = data; fLogo.value = "custom"; sync(); }
    });
    sync();

    const foot = el("div", "dlg-footer");
    if (orig) {
      const del = el("button", "btn danger", T("tablo.delete"));
      del.onclick = () => {
        const l = locate(orig.id);
        l.list.splice(l.index, 1);
        closeDialog(); rerender();
      };
      foot.appendChild(del);
    }
    foot.appendChild(el("div", "sp"));
    const cancel = el("button", "btn", T("tablo.cancel"));
    cancel.onclick = closeDialog;
    const ok = el("button", "btn primary", T("tablo.save"));
    ok.onclick = () => {
      sync();
      if (!it.url) { fUrl.focus(); fUrl.style.borderColor = "#ff6b6b"; return; }
      it.url = normUrl(it.url);
      if (!it.title) it.title = hostOf(it.url);
      if (it.logoMode !== "custom") delete it.logoData;
      const destList = fFolder.value ? locate(fFolder.value).item.items : S.items;
      if (orig) {
        const l = locate(orig.id);
        if (l.list === destList) { l.list[l.index] = it; }
        else { l.list.splice(l.index, 1); destList.push(it); }
      } else {
        destList.push(it);
      }
      closeDialog(); rerender();
    };
    foot.append(cancel, ok);
    box.appendChild(foot);
    box.addEventListener("keydown", e => { if (e.key === "Enter" && e.target.tagName === "INPUT") ok.click(); });
  });
}

function openFolderDialog(id) {
  const f = id ? locate(id).item : null;
  openDialog(box => {
    box.appendChild(el("h3", null, f ? T("tablo.folder.name") : T("tablo.folder.new_title")));
    const fTitle = textInput(f ? f.title : "", T("tablo.folder.name_placeholder"));
    box.appendChild(row(T("tablo.name"), fTitle));
    const foot = el("div", "dlg-footer");
    if (f) {
      const un = el("button", "btn", T("tablo.folder.ungroup"));
      un.onclick = () => { closeDialog(); ungroupFolder(f.id); };
      const del = el("button", "btn danger", T("tablo.delete"));
      del.onclick = () => { closeDialog(); deleteFolder(f.id); };
      foot.append(del, un);
    }
    foot.appendChild(el("div", "sp"));
    const cancel = el("button", "btn", T("tablo.cancel"));
    cancel.onclick = closeDialog;
    const ok = el("button", "btn primary", f ? T("tablo.save") : T("tablo.folder.create"));
    ok.onclick = () => {
      const title = fTitle.value.trim();
      if (f) f.title = title;
      else S.items.push({ type: "folder", id: uid(), title: title || T("tablo.folder.name"), items: [] });
      if (f && openFolderId === f.id) foTitle.value = title;
      closeDialog(); rerender();
    };
    foot.append(cancel, ok);
    box.appendChild(foot);
    fTitle.addEventListener("keydown", e => { if (e.key === "Enter") ok.click(); });
  });
}

/* =========================================================
   SETTINGS PANEL
========================================================= */

const settingsEl = $("#settings");
const gear = $("#gear");
function openSettings() { settingsEl.classList.add("open"); gear.classList.add("active"); keepWeather(); }
function closeSettings() { settingsEl.classList.remove("open"); gear.classList.remove("active"); }
gear.addEventListener("click", () => settingsEl.classList.contains("open") ? closeSettings() : openSettings());
$(".st-close", settingsEl).addEventListener("click", closeSettings);
document.addEventListener("mousedown", e => {
  if (!settingsEl.classList.contains("open")) return;
  if (settingsEl.contains(e.target) || gear.contains(e.target) || dlg.contains(e.target) || pop.contains(e.target)) return;
  closeSettings();
});

// controls bound to settings
function bind(input, path, parse = v => v) {
  input.addEventListener("input", () => {
    setPath(S, path, parse(input.type === "checkbox" ? input.checked : input.value));
    applySettings(); updateClock(); save();
    if (path.startsWith("tiles.")) renderMain();
  });
}
function cRange(label, path, min, max, step = 1, unit = "") {
  const r = rangeInput(getPath(S, path), min, max, step, unit);
  bind(r.input, path, Number);
  return row(label, ...r.children);
}
function cColor(label, path) {
  const c = colorInput(getPath(S, path)); bind(c, path); return row(label, c);
}
function cSelect(label, path, opts, num = false) {
  const s = selectInput(opts.map(o => Array.isArray(o) ? o : [o, o]), String(getPath(S, path)));
  bind(s, path, num ? Number : v => v);
  return row(label, s);
}
function cSwitch(label, path) {
  const s = switchInput(getPath(S, path)); bind(s.input, path, Boolean); return row(label, s);
}
function cFont(label, path) {
  const hint = el("div", "font-hint", T("tablo.panel.font_missing"));
  hint.dataset.path = path;
  hint.style.display = missingFonts.has(getPath(S, path)) ? "" : "none";
  const r = cSelect(label, path, PANEL.fonts.filter(f => !f[2] || f[2] === path));
  r.addEventListener("input", updateFontHints);
  const wrap = el("div");
  wrap.append(r, hint);
  return wrap;
}
const section = t => el("div", "st-section", t);
// Tabs are described in panel.js; here is only what cannot be described by a one-line setting.
const CUSTOM = {
  city: () => {
    const find = textInput("", T("tablo.panel.find_city"));
    find.classList.add("wt-search");
    find.addEventListener("input", () => searchCity(find.value));
    setTimeout(() => { renderWeatherCard(); keepWeather(); });
    return [row(T("tablo.panel.city"), find), el("div", "wt-found"), el("div", "wt-card")];
  },
  source: () => {
    const link = (text, url) => { const a = el("a", null, text); a.href = url; a.target = "_blank"; a.rel = "noopener"; return a; };
    const source = el("div", "wt-note");
    source.append(...parts("tablo.panel.weather_source", {
      source: link("Open-Meteo.com", "https://open-meteo.com/"),
      license: link("CC BY 4.0", "https://creativecommons.org/licenses/by/4.0/"),
      cities: link("GeoNames", "https://www.geonames.org/"),
    }));
    return [source];
  },
  tilesAdd: () => {
    const box = el("div", "btn-row");
    const b1 = el("button", "btn primary", T("tablo.panel.add_site")); b1.onclick = () => openLinkDialog(null, null);
    const b2 = el("button", "btn", T("tablo.panel.add_folder")); b2.onclick = () => openFolderDialog(null);
    box.append(b1, b2);
    return [box];
  },
  tilesList: () => {
    const box = el("div", "btn-row");
    const rst = el("button", "btn danger", T("tablo.panel.reset_tiles"));
    rst.onclick = () => {
      if (!confirm(T("tablo.panel.reset_tiles_question"))) return;
      if (openFolderId) closeFolder(true);
      S.items = languageItems(); rerender();
    };
    box.appendChild(rst);
    return [el("div", "bm-list"), box, noteEl(T("tablo.panel.tiles_note"))];
  },
  tryFolder: () => {
    const test = el("button", "btn primary", T("tablo.panel.try_folder"));
    test.onclick = tryFolder;
    const r = el("div", "btn-row"); r.appendChild(test);
    return [r];
  },
  wallpaper: () => {
    const pv = el("div", "wp-preview");
    const up = el("button", "btn primary", T("tablo.panel.upload_wallpaper"));
    up.onclick = async () => {
      const f = await readImageFile(0);
      if (!f) return;
      try {
        if (f.size > 40 * 1024 * 1024) throw new Error(T("tablo.panel.wallpaper_too_big", { size: 40 }));
        const image = await toBase64(f);
        S.wallpaper.custom = true; save(); flushSave();
        tell({ op: "wallpaper", image }); // its address comes back (takeData)
      } catch (e) { alert(T("tablo.panel.wallpaper_failed", { error: e.message })); }
    };
    const rs = el("button", "btn", T("tablo.panel.standard_wallpaper"));
    rs.onclick = async () => {
      S.wallpaper.custom = false; save(); flushSave();
      tell({ op: "wallpaper", image: null });
      loadWallpaper();
    };
    const br = el("div", "btn-row"); br.append(up, rs);
    setTimeout(loadWallpaper);
    return [pv, br];
  },
  reset: () => {
    const rs = el("button", "btn danger", T("tablo.panel.reset_all"));
    rs.onclick = async () => {
      if (!confirm(T("tablo.panel.reset_all_question"))) return;
      if (openFolderId) closeFolder(true);
      localStorage.removeItem(LS_KEY);
      try { await idb.del("wallpaper"); } catch {}
      stored = { settings: null, wallpaper: null };
      loadSettings(); save(); flushSave(); tell({ op: "wallpaper", image: null }); applySettings(); updateClock(); renderMain(); loadWallpaper(); renderTab();
    };
    const r2 = el("div", "btn-row"); r2.append(rs);
    return [r2];
  },
};

function noteEl(text) {
  const d = el("div", null, text);
  d.style.cssText = "color:#999;font-size:12px;margin-top:8px;line-height:1.5";
  return d;
}

// "Tile look" or "Preview animation" was clicked in the browser settings
function showAsked(m) {
  if (m.what === "folder") tryFolder();
  else if (m.what === "tile" && locate(m.id)) {
    closeSettings();
    if (locate(m.id).item.type === "folder") openFolderDialog(m.id); else openLinkDialog(m.id);
  }
}

function tryFolder() {
  const f = folders()[0];
  if (!f) return alert(T("tablo.panel.no_folders"));
  closeSettings();
  setTimeout(() => openFolder(f.id), 380);
}

function controlFor(r) {
  if (r.type === "section") return [section(r.label)];
  if (r.type === "note") return [noteEl(r.label)];
  if (r.type === "custom") return CUSTOM[r.name]();
  if (r.type === "switch") return [cSwitch(r.label, r.path)];
  if (r.type === "color") return [cColor(r.label, r.path)];
  if (r.type === "font") return [cFont(r.label, r.path)];
  if (r.type === "weight") return [cSelect(r.label, r.path, PANEL.weights, true)];
  if (r.type === "select") return [cSelect(r.label, r.path, r.options)];
  if (r.type === "url") {
    const i = textInput(getPath(S, r.path), r.placeholder);
    bind(i, r.path);
    return [row(r.label, i)];
  }
  const out = [cRange(r.label, r.path, r.min, r.max, r.step, r.unit)];
  if (r.hint) { const d = noteEl(r.hint); d.style.margin = "-2px 0 6px 130px"; out.push(d); }
  return out;
}

function tabControls(id) {
  const out = [], checks = [];
  for (const r of PANEL.tabs.find(tab => tab.id === id).rows) {
    const nodes = controlFor(r);
    if (r.when) checks.push(() => nodes.forEach(n => { n.style.display = getPath(S, r.when[0]) === r.when[1] ? "" : "none"; }));
    out.push(...nodes);
  }
  const check = () => checks.forEach(c => c());
  if (checks.length) out.forEach(n => n.addEventListener("input", check));
  check();
  return out;
}

let curTab = "clock";
function renderTabs() {
  const box = $("#stTabs");
  box.innerHTML = "";
  for (const { id, name } of PANEL.tabs) {
    const b = el("button", "st-tab" + (id === curTab ? " active" : ""), name);
    b.onclick = () => { curTab = id; renderTabs(); renderTab(); };
    box.appendChild(b);
  }
}
function renderTab() {
  const body = $("#stBody");
  body.innerHTML = "";
  tabControls(curTab).forEach(n => body.appendChild(n));
  renderBookmarkList();
  body.scrollTop = 0;
}

function renderBookmarkList() {
  const box = $(".bm-list", settingsEl);
  if (!box) return;
  box.innerHTML = "";
  const line = (it, list, idx, child) => {
    const r = el("div", "bm-item" + (child ? " child" : "") + (it.type === "folder" ? " folder" : ""));
    const sw = el("div", "sw");
    if (it.type === "folder") { sw.textContent = "📁"; sw.style.cssText += ";display:flex;align-items:center;justify-content:center"; }
    else sw.appendChild(faceEl(it, true));
    r.appendChild(sw);
    r.appendChild(el("div", "nm", (it.title || (it.type === "folder" ? T("tablo.untitled") : hostOf(it.url))) +
      (it.type === "folder" ? `  (${it.items.length})` : "")));
    const btn = (txt, title, fn, dis) => {
      const b = el("button", null, txt); b.title = title; b.disabled = !!dis;
      b.onclick = fn; r.appendChild(b);
    };
    btn("↑", T("tablo.panel.move_up"), () => { [list[idx - 1], list[idx]] = [list[idx], list[idx - 1]]; rerender(); }, idx === 0);
    btn("↓", T("tablo.panel.move_down"), () => { [list[idx + 1], list[idx]] = [list[idx], list[idx + 1]]; rerender(); }, idx === list.length - 1);
    if (it.type === "folder") {
      btn("+", T("tablo.panel.add_to_folder"), () => openLinkDialog(null, it.id));
      btn("✎", T("tablo.panel.rename"), () => openFolderDialog(it.id));
      btn("✕", T("tablo.menu.delete_folder"), () => deleteFolder(it.id));
    } else {
      btn("✎", T("tablo.menu.edit"), () => openLinkDialog(it.id));
      btn("✕", T("tablo.delete"), () => { list.splice(idx, 1); rerender(); });
    }
    box.appendChild(r);
    if (it.type === "folder") it.items.forEach((c, j) => line(c, it.items, j, true));
  };
  S.items.forEach((it, i) => line(it, S.items, i, false));
}

/* =========================================================
   SEARCH
========================================================= */

// Search engine and buttons on the right come from the browser settings: { url: "https://…?q=", buttons: [{ builtin, name, hint, url, icon }] }
const searchUrl = q => ((stored.search && stored.search.url) || "https://www.google.com/search?q=") + encodeURIComponent(q);
const input = $("#search");
const suggestions = $("#suggestions");
let sugActive = -1;
// bookmarks and search engine suggestions, the list rows and what was typed by hand
let sugBookmarks = [], sugServices = [], sugWeb = [], sugRows = [], sugTyped = "", sugDrawn = "";
let sugOpen = false, sugAnim = null;

// showing and hiding suggestions: the window slides down in height from the search box
function setSuggestions(show, instant = false, fromH = null) {
  const shown = suggestions.style.display === "block";
  if (!show && !shown) { sugOpen = false; return; }
  const from = fromH ?? (shown ? suggestions.getBoundingClientRect().height : 0);
  if (sugAnim) { sugAnim.onfinish = null; sugAnim.cancel(); sugAnim = null; }
  sugOpen = show;
  const dur = instant ? 0 : S.anim.suggest;
  if (!show) {
    if (!dur) { suggestions.style.display = "none"; return; }
    sugAnim = suggestions.animate([{ height: from + "px" }, { height: "0px" }],
      { duration: dur * 0.8, easing: "ease-in", fill: "forwards" });
    sugAnim.onfinish = () => { suggestions.style.display = "none"; sugAnim.cancel(); sugAnim = null; };
    return;
  }
  suggestions.style.display = "block";
  fitSuggestions();
  const to = suggestions.getBoundingClientRect().height;
  if (!dur || from === to) return;
  sugAnim = suggestions.animate([{ height: from + "px" }, { height: to + "px" }],
    { duration: dur, easing: "cubic-bezier(.2,.8,.3,1)" });
  sugAnim.onfinish = () => { sugAnim = null; };
}

// the suggestion list does not go past the bottom edge of the window: what does not fit scrolls inside it
function fitSuggestions() {
  const sc = $("#searchContainer"), box = sc.getBoundingClientRect();
  // the focused line grows smoothly about its middle (tablo.css): compute for the final size at once
  const zoom = 1.015, edge = 12, gap = 6;
  const room = (innerHeight - edge - (box.top + box.height / 2)) / zoom - sc.offsetHeight / 2 - gap;
  const max = Math.max(80, Math.floor(room));
  suggestions.style.maxHeight = max + "px";
  // by content height, not the box: the box may still be sliding out at this moment
  const last = suggestions.lastElementChild;
  suggestions.classList.toggle("long", !!last && last.offsetTop + last.offsetHeight > max);
}
const refitSuggestions = () => { if (sugOpen) fitSuggestions(); };
window.addEventListener("resize", refitSuggestions);
window.addEventListener("scroll", refitSuggestions, { passive: true });

// after navigation the search box must be empty
function clearSearch() {
  input.value = "";
  sugActive = -1;
  setSuggestions(false, true);
  suggestions.innerHTML = "";
  sugBookmarks = []; sugServices = []; sugWeb = []; sugRows = [];
}
// on return by the "Back" button the browser may restore the old text
window.addEventListener("pageshow", clearSearch);

// a path to a file on disk (C:\…, S:/…, in quotes, file:///C:/…) is opened by the program: an https page is not allowed to
function openFile(q, newTab) {
  if (!host || !/^["\u202A\s]*[a-z]:[\\/]|^file:\/+[a-z]:/i.test(q)) return false;
  clearSearch();
  tell({ op: "file", path: q, newTab: !!newTab });
  return true;
}

function go(q) {
  q = q.trim();
  if (!q || openFile(q)) return;
  const url = /^[a-z][a-z0-9+.-]*:\/\//i.test(q) || /^(localhost(:\d+)?|[\w-]+(\.[\w-]+)*\.[a-zа-яё]{2,}(:\d+)?)(\/\S*)?$/i.test(q)
    ? normUrl(q)
    : searchUrl(q);
  clearSearch();
  location.href = url;
}

/* ---------- buttons in the search box ---------- */

const SEARCH_SVG = '<svg viewBox="0 0 24 24" width="22" height="22"><path fill="currentColor" d="M10 2a8 8 0 0 1 6.32 12.9l5.39 5.4-1.41 1.41-5.4-5.39A8 8 0 1 1 10 2zm0 2a6 6 0 1 0 0 12 6 6 0 0 0 0-12z"/></svg>';

function buttonIcon(b) {
  if (b.builtin) {
    const sp = el("span", "sbtn-svg");
    sp.innerHTML = SEARCH_SVG;
    return sp;
  }
  if (b.icon) {
    const img = el("img"); img.src = b.icon; img.alt = ""; return img;
  }
  // a custom button without a picture is a letter, as in the address bar
  return el("div", "letter", (b.name || hostOf(b.url) || "?")[0].toUpperCase());
}

function buttonUrl(b, q) {
  const enc = encodeURIComponent(q);
  return b.url.includes("{q}") ? b.url.split("{q}").join(enc) : b.url + enc;
}

function runButton(b, newTab) {
  const q = input.value.trim();
  if (b.builtin) {
    if (!q) { input.focus(); return; }
    if (newTab) { if (openFile(q, true)) return; window.open(searchUrl(q), "_blank"); clearSearch(); }
    else go(q);
    return;
  }
  const url = buttonUrl(b, q);
  clearSearch();
  if (newTab) window.open(url, "_blank"); else location.href = url;
}

function renderSearchButtons() {
  const box = $("#searchButtons");
  if (!box) return;
  box.innerHTML = "";
  const s = S.search;
  const size = Math.round(s.height * 0.72);
  const list = (stored.search && stored.search.buttons) || [];
  list.forEach(b => {
    const btn = el("button", b.builtin ? "sbtn" : "sbtn ext");
    btn.type = "button";
    btn.dataset.tip = b.hint || b.name || "";
    btn.setAttribute("aria-label", b.hint || b.name || "");
    btn.style.setProperty("--s", size + "px");
    btn.style.color = s.color;
    btn.appendChild(buttonIcon(b));
    btn.addEventListener("mousedown", e => e.preventDefault());
    btn.addEventListener("click", e => runButton(b, e.ctrlKey || e.metaKey));
    btn.addEventListener("auxclick", e => { if (e.button === 1) runButton(b, true); });
    box.appendChild(btn);
  });
  box.style.right = Math.round((s.height - size) / 2 + 4) + "px";
  $("#search").style.paddingRight = (list.length ? list.length * (size + 2) + 24 : 24) + "px";
}

input.addEventListener("keydown", e => {
  const items = sugRows.map(r => r.node);
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    if (!items.length || !sugOpen) return;
    e.preventDefault();
    sugActive += e.key === "ArrowDown" ? 1 : -1;
    if (sugActive >= items.length) sugActive = -1;
    if (sugActive < -1) sugActive = items.length - 1;
    items.forEach((n, i) => n.classList.toggle("active", i === sugActive));
    if (sugActive >= 0) items[sugActive].scrollIntoView({ block: "nearest" });
    else suggestions.scrollTop = 0;
    input.value = sugActive >= 0 ? sugRows[sugActive].fill : sugTyped;
  } else if (e.key === "Enter") {
    const row = sugOpen && sugRows[sugActive];
    if (row && row.bookmark) openBookmark(row.fill, e.ctrlKey); else go(input.value);
  } else if (e.key === "Escape") {
    setSuggestions(false);
  }
});

input.addEventListener("input", () => {
  const q = input.value.trim();
  sugActive = -1;
  sugTyped = input.value;
  if (!q) { tell({ op: "find", q }); sugBookmarks = []; sugServices = []; sugWeb = []; setSuggestions(false); return; }
  tell({ op: "find", q });
  if (q.length < 2) { sugServices = []; sugWeb = []; drawSuggestions(); return; }
});

// suggestions of the search engine chosen in the browser
function showWeb(m) {
  if (m.q !== input.value.trim()) return;
  sugWeb = m.list;
  drawSuggestions();
}

// browser bookmarks matching the typed text (answer to find)
function showBookmarks(m) {
  if (m.q !== input.value.trim()) return; // typing has moved on
  sugBookmarks = m.list;
  drawSuggestions();
}

// popular services: their links are sent by search engines
function showServices(m) {
  if (m.q !== input.value.trim()) return;
  if (!m.list.length && !sugServices.length) return;
  sugServices = m.list;
  drawSuggestions();
}

function openBookmark(url, newTab) {
  clearSearch();
  tell({ op: "open", url, newTab: !!newTab });
}

const GLOBE_SVG = '<svg viewBox="0 0 24 24" width="18" height="18"><path fill="none" stroke="currentColor" stroke-width="1.6" d="M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM3 12h18M12 3c5 5 5 13 0 18M12 3c-5 5-5 13 0 18"/></svg>';

// bookmarks and popular services on top, search engine suggestions under the line
function drawSuggestions() {
  // the list was redrawn while arrowing through it: the selection stays on the same row
  const chosen = sugActive >= 0 && sugRows[sugActive] ? sugRows[sugActive].fill : null;
  // height before replacing the list, so the window resizes smoothly to the new suggestions
  const prevH = suggestions.style.display === "block" ? suggestions.getBoundingClientRect().height : 0;
  // suggestions for the same query arrive in parts: the scroll position is not reset
  const scrolled = sugDrawn === sugTyped ? suggestions.scrollTop : 0;
  sugDrawn = sugTyped;
  suggestions.innerHTML = "";
  sugRows = [];
  const add = (fill, bookmark, icon, ...body) => {
    const node = el("div", "suggestion");
    const ic = el("span", "sug-icon");
    ic.appendChild(icon);
    node.append(ic, ...body);
    node.onclick = e => bookmark ? openBookmark(fill, e.ctrlKey || e.metaKey) : go(fill);
    suggestions.appendChild(node);
    sugRows.push({ node, fill, bookmark });
  };
  const svg = code => { const s = el("span", "sug-svg"); s.innerHTML = code; return s; };
  const same = u => u.replace(/^https?:\/\/(www\.)?|\/$/g, "").toLowerCase();
  const services = sugServices.filter(s => !sugBookmarks.some(b => same(b.url) === same(s.url)));
  const site = (b, bookmark) => {
    let icon = svg(GLOBE_SVG);
    if (b.icon) { icon = el("img"); icon.src = b.icon; icon.alt = ""; }
    add(b.url, bookmark, icon, el("span", "sug-text", b.title), el("span", "sug-host", b.host));
  };
  sugBookmarks.forEach(b => site(b, true));
  services.forEach(s => site(s, false));
  if (sugRows.length && sugWeb.length) suggestions.appendChild(el("div", "sug-line"));
  sugWeb.forEach(text => add(text, false, svg(SEARCH_SVG), el("span", "sug-text", text)));
  sugActive = chosen == null ? -1 : sugRows.findIndex(r => r.fill === chosen);
  if (sugActive >= 0) sugRows[sugActive].node.classList.add("active");
  setSuggestions(sugRows.length > 0, false, prevH);
  suggestions.scrollTop = scrolled;
}

document.addEventListener("click", e => {
  if (!$("#searchContainer").contains(e.target)) setSuggestions(false);
});

/* =========================================================
   PASTE (CTRL+V): text goes into the search box, pictures are ignored
========================================================= */

const isEditable = n => n && (n.isContentEditable ||
  n.tagName === "TEXTAREA" || (n.tagName === "INPUT" && !/^(button|checkbox|radio|range|color|file|submit)$/.test(n.type)));

document.addEventListener("paste", e => {
  if (isEditable(e.target)) return;
  e.preventDefault();
  if (dlg.classList.contains("open") || settingsEl.classList.contains("open")) return;
  const text = e.clipboardData.getData("text/plain").replace(/\s*[\r\n]+\s*/g, " ").trim();
  if (!text) return;
  input.focus();
  input.setRangeText(text, input.selectionStart, input.selectionEnd, "end");
  input.dispatchEvent(new Event("input", { bubbles: true }));
});

/* =========================================================
   KEYS
========================================================= */

document.addEventListener("keydown", e => {
  if (e.key !== "Escape") return;
  if (pop.classList.contains("open")) hidePopover();
  else if (dlg.classList.contains("open")) closeDialog();
  else if (openFolderId) closeFolder();
  else if (settingsEl.classList.contains("open")) closeSettings();
});

/* =========================================================
   START
========================================================= */

loadSettings();
applySettings();
updateClock();
setInterval(updateClock, 1000);
renderMain();
renderTabs();
renderTab();
loadWallpaper();
moveOldSettings();
if (stored.show) showAsked(stored.show);

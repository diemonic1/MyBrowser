// Description of tablo settings: both the panel under the gear (tablo.js) and the "Start tab" section in the browser
// settings (SettingsPage.Start.cs) are built from it. Add a new setting here and it appears in both places.
// Texts are keys: "@tablo.panel.…" is a string from Locales/<language>.json, substituted by TabloPage.cs. A tab id is a name for the code.
// Inside PANEL is strict JSON without comments: the program reads it from the first "{" after "=" to the last "}".
// label is the caption in the panel; title and hint are the name and explanation in the browser settings (if absent, label is used).
// fonts: font and caption; the third item is the only setting where it can be chosen (the font has digits only).
// defaults and items are the Russian set; sets are how the others differ from it, by language, "*" is for all not listed (Core/TabloDefaults.cs).
// custom is what each side draws itself; when means show only if another setting has this value.
const PANEL = {
"defaults": {
  "clock": {"show": true, "font": "Special Sans Digits", "weight": 400, "size": 90, "height": 100, "color": "#ffffff", "spacing": 0, "seconds": false, "shadowColor": "#000000", "shadowOpacity": 0.5, "shadowX": 4, "shadowY": 5, "shadowBlur": 4},
  "date": {"show": true, "font": "Roboto", "weight": 300, "size": 20, "color": "#ffffff", "opacity": 0.85, "shadowColor": "#000000", "shadowOpacity": 0.6, "shadowX": 3, "shadowY": 2, "shadowBlur": 2, "position": "below", "gap": -9, "format": "long"},
  "weather": {"show": false, "city": null, "unit": "c", "icon": "color", "scale": 100, "site": "yandex", "siteUrl": ""},
  "layout": {"anchor": "flow", "align": "center", "top": 200, "offsetX": 0, "offsetY": -79},
  "backing": {"enabled": false, "color": "#000000", "opacity": 0.2, "blur": 0, "radius": 24, "padX": 40, "padY": 14},
  "search": {"show": true, "width": 1060, "height": 48, "radius": 30, "marginTop": 40, "fontSize": 18, "font": "Segoe UI", "weight": 400, "bg": "#f5f5f5", "bgOpacity": 1, "color": "#000000", "blur": 0, "shadow": true},
  "tiles": {"width": 230, "height": 145, "gap": 10, "radius": 14, "marginTop": 50, "align": "center", "labelSize": 14, "perRow": 4, "folderOpacity": 0.15, "folderCols": 4},
  "wallpaper": {"custom": false, "dim": 7, "blur": 0},
  "anim": {"type": "zoom", "duration": 420, "stagger": true, "suggest": 160}
},
"items": [
  {"type": "link", "title": "@tablo.default_tiles.vk", "url": "https://vk.com/", "label": "hide", "bg": "#2562a7", "logoScale": 95},
  {"type": "link", "title": "YouTube", "url": "https://www.youtube.com/", "label": "hide", "bg": "#c52020", "logoScale": 110},
  {"type": "folder", "title": "@tablo.default_tiles.shops", "items": [{"type": "link", "title": "@tablo.default_tiles.mvideo", "url": "https://www.mvideo.ru/", "logoMode": "custom", "logoData": "icons/logo-mvideo.png", "logoScale": 115}, {"type": "link", "title": "@tablo.default_tiles.ozon", "url": "https://www.ozon.ru/my/favorites", "label": "hide"}, {"type": "link", "title": "Wildberries", "url": "https://www.wildberries.ru/", "logoMode": "custom", "logoData": "icons/logo-wildberries.png", "label": "hide", "logoScale": 120}, {"type": "link", "title": "@tablo.default_tiles.yandex_market", "url": "https://market.yandex.ru/", "logoMode": "custom", "logoData": "icons/logo-ymarket.png", "label": "hide", "bg": "#ff4112", "logoScale": 135}, {"type": "link", "title": "Megamarket", "url": "https://megamarket.ru/", "logoMode": "custom", "logoData": "icons/logo-megamarket.png", "bg": "#f5f5f5"}, {"type": "link", "title": "AliExpress", "url": "https://aliexpress.ru/", "logoMode": "custom", "logoData": "icons/logo-aliexpress.png", "logoScale": 120}, {"type": "link", "title": "lamoda", "url": "https://www.lamoda.ru/", "logoMode": "custom", "logoData": "icons/logo-lamoda.png", "logoScale": 115}, {"type": "link", "title": "DNS", "url": "https://www.dns-shop.ru/", "logoMode": "custom", "logoData": "icons/logo-dns.png", "bg": "#ea7e23", "logoScale": 105}]},
  {"type": "folder", "title": "@tablo.default_tiles.yandex", "items": [{"type": "link", "title": "@tablo.default_tiles.images", "url": "https://yandex.ru/images/"}, {"type": "link", "title": "@tablo.default_tiles.maps", "url": "https://yandex.ru/maps/"}, {"type": "link", "title": "@tablo.default_tiles.weather", "url": "https://yandex.ru/pogoda/"}, {"type": "link", "title": "@tablo.default_tiles.translate", "url": "https://translate.yandex.ru/"}, {"type": "link", "title": "@tablo.default_tiles.mail", "url": "https://mail.yandex.ru/"}, {"type": "link", "title": "@tablo.default_tiles.disk", "url": "https://disk.yandex.ru/"}, {"type": "link", "title": "@tablo.default_tiles.taxi", "url": "https://taxi.yandex.ru/"}, {"type": "link", "title": "@tablo.default_tiles.auto_ru", "url": "https://auto.ru/"}, {"type": "link", "title": "@tablo.default_tiles.yandex", "url": "https://ya.ru/"}, {"type": "link", "title": "@tablo.default_tiles.music", "url": "https://music.yandex.ru/"}, {"type": "link", "title": "@tablo.default_tiles.food", "url": "https://eda.yandex.ru/"}, {"type": "link", "title": "@tablo.default_tiles.market", "url": "https://market.yandex.ru/"}]}
],
"sets": {
  "ru": {},
  "*": {"weather": {"site": "weathercom"}, "items": [
    {"type": "link", "title": "YouTube", "url": "https://www.youtube.com/", "label": "hide", "bg": "#c52020", "logoScale": 110},
    {"type": "link", "title": "Gmail", "url": "https://mail.google.com/"},
    {"type": "link", "title": "Google Maps", "url": "https://www.google.com/maps"},
    {"type": "link", "title": "ChatGPT", "url": "https://chatgpt.com/"},
    {"type": "link", "title": "Wikipedia", "url": "https://www.wikipedia.org/"},
    {"type": "link", "title": "Google Translate", "url": "https://translate.google.com/"},
    {"type": "link", "title": "Google Drive", "url": "https://drive.google.com/"},
    {"type": "link", "title": "Reddit", "url": "https://www.reddit.com/"}
  ]}
},
"fonts": [
  ["Segoe UI", "Segoe UI"],
  ["Arial", "Arial"],
  ["Verdana", "Verdana"],
  ["Tahoma", "Tahoma"],
  ["Trebuchet MS", "Trebuchet MS"],
  ["Georgia", "Georgia"],
  ["Times New Roman", "Times New Roman"],
  ["Consolas", "Consolas"],
  ["Courier New", "Courier New"],
  ["Bahnschrift", "Bahnschrift"],
  ["Impact", "Impact"],
  ["Inter", "Inter  (Google)"],
  ["Roboto", "Roboto  (Google)"],
  ["Roboto Thin", "Roboto Thin  (Google)"],
  ["Roboto Light", "Roboto Light  (Google)"],
  ["Roboto Bold", "Roboto Bold  (Google)"],
  ["Montserrat", "Montserrat  (Google)"],
  ["Rubik", "Rubik  (Google)"],
  ["Oswald", "Oswald  (Google)"],
  ["Comfortaa", "Comfortaa  (Google)"],
  ["Unbounded", "Unbounded  (Google)"],
  ["Playfair Display", "Playfair Display  (Google)"],
  ["JetBrains Mono", "JetBrains Mono  (Google)"],
  ["Orbitron", "Orbitron  (Google)"],
  ["Lobster", "Lobster  (Google)"],
  ["Russo One", "Russo One  (Google)"],
  ["Press Start 2P", "Press Start 2P  (Google)"],
  ["Tablo Sans Text Thin", "Tablo Sans Text Thin"],
  ["Tablo Sans Text Light", "Tablo Sans Text Light"],
  ["Tablo Sans Text Regular", "Tablo Sans Text Regular"],
  ["Tablo Sans Text Regular Italic", "Tablo Sans Text Regular Italic"],
  ["Tablo Sans Text Medium", "Tablo Sans Text Medium"],
  ["Tablo Sans Text Bold", "Tablo Sans Text Bold"],
  ["Tablo Sans Display Thin", "Tablo Sans Display Thin"],
  ["Tablo Sans Display Light", "Tablo Sans Display Light"],
  ["Tablo Sans Display Regular", "Tablo Sans Display Regular"],
  ["Tablo Sans Display Regular Italic", "Tablo Sans Display Regular Italic"],
  ["Tablo Sans Display Bold", "Tablo Sans Display Bold"],
  ["Special Sans Digits", "Special Sans Digits", "clock.font"]
],
"weights": [["100", "@tablo.panel.weights.thin"], ["200", "200"], ["300", "@tablo.panel.weights.light"], ["400", "@tablo.panel.weights.regular"], ["500", "500"], ["600", "600"], ["700", "@tablo.panel.weights.bold"], ["800", "800"], ["900", "900"]],
"tabs": [
  {"id": "clock", "name": "@tablo.panel.tabs.clock", "rows": [
    {"type": "switch", "path": "clock.show", "label": "@tablo.panel.show", "title": "@tablo.panel.clock.show"},
    {"type": "switch", "path": "clock.seconds", "label": "@tablo.panel.clock.seconds"},
    {"type": "range", "path": "clock.size", "label": "@tablo.panel.size", "min": 20, "max": 300, "step": 1, "unit": "px"},
    {"type": "range", "path": "clock.height", "label": "@tablo.panel.clock.height", "min": 50, "max": 100, "step": 1, "unit": "%", "hint": "@tablo.panel.clock.height_hint"},
    {"type": "range", "path": "clock.spacing", "label": "@tablo.panel.clock.spacing", "min": -10, "max": 30, "step": 1, "unit": "px", "title": "@tablo.panel.clock.spacing_title"},
    {"type": "font", "path": "clock.font", "label": "@tablo.panel.font"},
    {"type": "weight", "path": "clock.weight", "label": "@tablo.panel.weight", "title": "@tablo.panel.weight_title"},
    {"type": "color", "path": "clock.color", "label": "@tablo.panel.color"},
    {"type": "section", "label": "@tablo.panel.shadow"},
    {"type": "color", "path": "clock.shadowColor", "label": "@tablo.panel.shadow_color"},
    {"type": "range", "path": "clock.shadowOpacity", "label": "@tablo.panel.opacity_short", "min": 0, "max": 1, "step": 0.05, "unit": "", "title": "@tablo.panel.shadow_opacity_title", "hint": "@tablo.panel.shadow_opacity_hint"},
    {"type": "range", "path": "clock.shadowX", "label": "@tablo.panel.shadow_x", "min": -20, "max": 20, "step": 1, "unit": "px", "title": "@tablo.panel.shadow_x_title"},
    {"type": "range", "path": "clock.shadowY", "label": "@tablo.panel.shadow_y", "min": -20, "max": 20, "step": 1, "unit": "px", "title": "@tablo.panel.shadow_y_title"},
    {"type": "range", "path": "clock.shadowBlur", "label": "@tablo.panel.blur", "min": 0, "max": 40, "step": 1, "unit": "px"},
    {"type": "section", "label": "@tablo.panel.position"},
    {"type": "select", "path": "layout.anchor", "label": "@tablo.panel.layout.anchor", "options": [["flow", "@tablo.panel.layout.above_search"], ["center", "@tablo.panel.layout.screen_center"], ["top-left", "@tablo.panel.layout.top_left"], ["top-right", "@tablo.panel.layout.top_right"], ["bottom-left", "@tablo.panel.layout.bottom_left"], ["bottom-right", "@tablo.panel.layout.bottom_right"]], "title": "@tablo.panel.layout.anchor_title"},
    {"type": "select", "path": "layout.align", "label": "@tablo.panel.align", "options": [["left", "@tablo.panel.align_left"], ["center", "@tablo.panel.align_center"], ["right", "@tablo.panel.align_right"]]},
    {"type": "range", "path": "layout.top", "label": "@tablo.panel.margin_top", "min": 0, "max": 600, "step": 1, "unit": "px"},
    {"type": "range", "path": "layout.offsetX", "label": "@tablo.panel.layout.offset_x", "min": -800, "max": 800, "step": 1, "unit": "px", "title": "@tablo.panel.layout.offset_x_title"},
    {"type": "range", "path": "layout.offsetY", "label": "@tablo.panel.layout.offset_y", "min": -400, "max": 400, "step": 1, "unit": "px", "title": "@tablo.panel.layout.offset_y_title"},
    {"type": "section", "label": "@tablo.panel.backing.section"},
    {"type": "switch", "path": "backing.enabled", "label": "@tablo.panel.backing.enabled", "title": "@tablo.panel.backing.enabled_title"},
    {"type": "color", "path": "backing.color", "label": "@tablo.panel.color"},
    {"type": "range", "path": "backing.opacity", "label": "@tablo.panel.opacity_short", "min": 0, "max": 1, "step": 0.05, "unit": "", "title": "@tablo.panel.opacity", "hint": "@tablo.panel.backing.opacity_hint"},
    {"type": "range", "path": "backing.blur", "label": "@tablo.panel.background_blur", "min": 0, "max": 40, "step": 1, "unit": "px"},
    {"type": "range", "path": "backing.radius", "label": "@tablo.panel.radius", "min": 0, "max": 100, "step": 1, "unit": "px"},
    {"type": "range", "path": "backing.padX", "label": "@tablo.panel.backing.pad_x", "min": 0, "max": 120, "step": 1, "unit": "px", "title": "@tablo.panel.backing.pad_x_title"},
    {"type": "range", "path": "backing.padY", "label": "@tablo.panel.backing.pad_y", "min": 0, "max": 80, "step": 1, "unit": "px", "title": "@tablo.panel.backing.pad_y_title"}
  ]},
  {"id": "date", "name": "@tablo.panel.tabs.date", "rows": [
    {"type": "switch", "path": "date.show", "label": "@tablo.panel.show", "title": "@tablo.panel.date.show"},
    {"type": "select", "path": "date.format", "label": "@tablo.panel.date.format", "options": [["long", "@tablo.panel.date.format_long"], ["full", "@tablo.panel.date.format_full"], ["short", "@tablo.panel.date.format_short"], ["num", "@tablo.panel.date.format_numbers"]]},
    {"type": "select", "path": "date.position", "label": "@tablo.panel.position", "options": [["below", "@tablo.panel.date.below"], ["above", "@tablo.panel.date.above"], ["right", "@tablo.panel.date.right"]]},
    {"type": "range", "path": "date.gap", "label": "@tablo.panel.date.gap", "min": -40, "max": 80, "step": 1, "unit": "px"},
    {"type": "range", "path": "date.size", "label": "@tablo.panel.size", "min": 8, "max": 120, "step": 1, "unit": "px"},
    {"type": "range", "path": "date.opacity", "label": "@tablo.panel.opacity", "min": 0.1, "max": 1, "step": 0.05, "unit": ""},
    {"type": "font", "path": "date.font", "label": "@tablo.panel.font"},
    {"type": "weight", "path": "date.weight", "label": "@tablo.panel.weight", "title": "@tablo.panel.weight_title"},
    {"type": "color", "path": "date.color", "label": "@tablo.panel.color"},
    {"type": "section", "label": "@tablo.panel.shadow"},
    {"type": "color", "path": "date.shadowColor", "label": "@tablo.panel.shadow_color"},
    {"type": "range", "path": "date.shadowOpacity", "label": "@tablo.panel.opacity_short", "min": 0, "max": 1, "step": 0.05, "unit": "", "title": "@tablo.panel.shadow_opacity_title", "hint": "@tablo.panel.shadow_opacity_hint"},
    {"type": "range", "path": "date.shadowX", "label": "@tablo.panel.shadow_x", "min": -20, "max": 20, "step": 1, "unit": "px", "title": "@tablo.panel.shadow_x_title"},
    {"type": "range", "path": "date.shadowY", "label": "@tablo.panel.shadow_y", "min": -20, "max": 20, "step": 1, "unit": "px", "title": "@tablo.panel.shadow_y_title"},
    {"type": "range", "path": "date.shadowBlur", "label": "@tablo.panel.blur", "min": 0, "max": 40, "step": 1, "unit": "px"}
  ]},
  {"id": "weather", "name": "@tablo.panel.tabs.weather", "rows": [
    {"type": "switch", "path": "weather.show", "label": "@tablo.panel.show", "title": "@tablo.panel.weather.show", "hint": "@tablo.panel.weather.show_hint"},
    {"type": "custom", "name": "city"},
    {"type": "range", "path": "weather.scale", "label": "@tablo.panel.size", "min": 50, "max": 150, "step": 5, "unit": "%"},
    {"type": "select", "path": "weather.unit", "label": "@tablo.panel.weather.unit", "options": [["c", "@tablo.panel.weather.celsius"], ["f", "@tablo.panel.weather.fahrenheit"]]},
    {"type": "select", "path": "weather.icon", "label": "@tablo.panel.weather.icon", "options": [["color", "@tablo.panel.weather.icon_color"], ["mono", "@tablo.panel.weather.icon_mono"]]},
    {"type": "section", "label": "@tablo.panel.weather.click_section"},
    {"type": "select", "path": "weather.site", "label": "@tablo.panel.weather.site", "options": [["yandex", "@tablo.panel.weather.site_yandex"], ["gismeteo", "@tablo.panel.weather.site_gismeteo"], ["weathercom", "@tablo.panel.weather.site_weather_com"], ["other", "@tablo.panel.weather.site_other"]]},
    {"type": "url", "path": "weather.siteUrl", "label": "@tablo.panel.weather.site_url", "title": "@tablo.panel.weather.site_url_title", "placeholder": "https://example.com", "when": ["weather.site", "other"]},
    {"type": "section", "label": "@tablo.panel.weather.source_section"},
    {"type": "custom", "name": "source"}
  ]},
  {"id": "search", "name": "@tablo.panel.tabs.search", "rows": [
    {"type": "switch", "path": "search.show", "label": "@tablo.panel.show", "title": "@tablo.panel.search.show"},
    {"type": "section", "label": "@tablo.panel.search.box_section"},
    {"type": "range", "path": "search.width", "label": "@tablo.panel.width", "min": 300, "max": 1600, "step": 10, "unit": "px"},
    {"type": "range", "path": "search.height", "label": "@tablo.panel.height", "min": 30, "max": 100, "step": 1, "unit": "px"},
    {"type": "range", "path": "search.radius", "label": "@tablo.panel.radius", "min": 0, "max": 50, "step": 1, "unit": "px"},
    {"type": "range", "path": "search.marginTop", "label": "@tablo.panel.margin_top", "min": 0, "max": 300, "step": 1, "unit": "px"},
    {"type": "font", "path": "search.font", "label": "@tablo.panel.font"},
    {"type": "weight", "path": "search.weight", "label": "@tablo.panel.weight", "title": "@tablo.panel.weight_title"},
    {"type": "range", "path": "search.fontSize", "label": "@tablo.panel.search.font_size", "min": 10, "max": 32, "step": 1, "unit": "px"},
    {"type": "color", "path": "search.bg", "label": "@tablo.panel.search.background"},
    {"type": "range", "path": "search.bgOpacity", "label": "@tablo.panel.opacity", "min": 0, "max": 1, "step": 0.05, "unit": "", "title": "@tablo.panel.search.background_opacity_title"},
    {"type": "range", "path": "search.blur", "label": "@tablo.panel.background_blur", "min": 0, "max": 40, "step": 1, "unit": "px"},
    {"type": "color", "path": "search.color", "label": "@tablo.panel.search.color"},
    {"type": "switch", "path": "search.shadow", "label": "@tablo.panel.shadow"},
    {"type": "note", "label": "@tablo.panel.search.engine_note"}
  ]},
  {"id": "tiles", "name": "@tablo.panel.tabs.tiles", "rows": [
    {"type": "custom", "name": "tilesAdd"},
    {"type": "section", "label": "@tablo.panel.tiles.section"},
    {"type": "range", "path": "tiles.width", "label": "@tablo.panel.width", "min": 80, "max": 400, "step": 1, "unit": "px"},
    {"type": "range", "path": "tiles.height", "label": "@tablo.panel.height", "min": 60, "max": 300, "step": 1, "unit": "px"},
    {"type": "range", "path": "tiles.gap", "label": "@tablo.panel.tiles.gap", "min": 0, "max": 40, "step": 1, "unit": "px"},
    {"type": "range", "path": "tiles.radius", "label": "@tablo.panel.radius", "min": 0, "max": 40, "step": 1, "unit": "px"},
    {"type": "range", "path": "tiles.marginTop", "label": "@tablo.panel.margin_top", "min": 0, "max": 300, "step": 1, "unit": "px"},
    {"type": "range", "path": "tiles.labelSize", "label": "@tablo.panel.tiles.label_size", "min": 9, "max": 24, "step": 1, "unit": "px"},
    {"type": "select", "path": "tiles.align", "label": "@tablo.panel.align", "options": [["left", "@tablo.panel.align_left"], ["center", "@tablo.panel.align_center"], ["right", "@tablo.panel.align_right"]]},
    {"type": "range", "path": "tiles.folderOpacity", "label": "@tablo.panel.tiles.folder_opacity", "min": 0, "max": 1, "step": 0.05, "unit": "", "title": "@tablo.panel.tiles.folder_opacity_title"},
    {"type": "range", "path": "tiles.folderCols", "label": "@tablo.panel.tiles.folder_columns", "min": 1, "max": 8, "step": 1, "unit": ""},
    {"type": "range", "path": "tiles.perRow", "label": "@tablo.panel.tiles.per_row", "min": 1, "max": 10, "step": 1, "unit": ""},
    {"type": "section", "label": "@tablo.panel.tiles.list_section"},
    {"type": "custom", "name": "tilesList"}
  ]},
  {"id": "anim", "name": "@tablo.panel.tabs.anim", "rows": [
    {"type": "section", "label": "@tablo.panel.anim.folder_section"},
    {"type": "select", "path": "anim.type", "label": "@tablo.panel.anim.type", "options": [["zoom", "@tablo.panel.anim.zoom"], ["pop", "@tablo.panel.anim.pop"], ["fade", "@tablo.panel.anim.fade"], ["slide", "@tablo.panel.anim.slide"], ["drop", "@tablo.panel.anim.drop"], ["flip", "@tablo.panel.anim.flip"], ["blur", "@tablo.panel.anim.blur"], ["none", "@tablo.panel.anim.none"]]},
    {"type": "range", "path": "anim.duration", "label": "@tablo.panel.anim.duration", "min": 0, "max": 1500, "step": 10, "unit": "@tablo.panel.anim.milliseconds", "hint": "@tablo.panel.anim.duration_hint"},
    {"type": "switch", "path": "anim.stagger", "label": "@tablo.panel.anim.stagger"},
    {"type": "custom", "name": "tryFolder"},
    {"type": "section", "label": "@tablo.panel.anim.suggest_section"},
    {"type": "range", "path": "anim.suggest", "label": "@tablo.panel.anim.duration", "min": 0, "max": 600, "step": 10, "unit": "@tablo.panel.anim.milliseconds", "hint": "@tablo.panel.anim.suggest_hint"}
  ]},
  {"id": "wallpaper", "name": "@tablo.panel.tabs.wallpaper", "rows": [
    {"type": "custom", "name": "wallpaper"},
    {"type": "section", "label": "@tablo.panel.wallpaper.dim_section"},
    {"type": "range", "path": "wallpaper.dim", "label": "@tablo.panel.wallpaper.dim", "min": -100, "max": 100, "step": 1, "unit": "%", "hint": "@tablo.panel.wallpaper.dim_hint"},
    {"type": "range", "path": "wallpaper.blur", "label": "@tablo.panel.blur", "min": 0, "max": 30, "step": 1, "unit": "px"}
  ]},
  {"id": "more", "name": "@tablo.panel.tabs.more", "rows": [
    {"type": "section", "label": "@tablo.panel.more.reset_section"},
    {"type": "custom", "name": "reset"},
    {"type": "note", "label": "@tablo.panel.more.storage_note"}
  ]}
]
};

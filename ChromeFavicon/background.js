// Проверяет иконки по адресам и отдаёт первую рабочую картинкой data:.
// Запрашиваются только адреса favicon.ico (своей страницы и основного домена) — страницы сайтов не открываются.

const cache = new Map(); // адрес → data: или null (только пока работает фоновый скрипт)

function toDataUrl(type, buffer) {
  const bytes = new Uint8Array(buffer);
  let binary = '';
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
  return 'data:' + type + ';base64,' + btoa(binary);
}

async function tryIcon(url) {
  if (cache.has(url)) return cache.get(url);
  let result = null;
  try {
    const r = await fetch(url, { credentials: 'include', redirect: 'follow', signal: AbortSignal.timeout(4000) }); // сайт может не отвечать вовсе
    const type = (r.headers.get('content-type') || '').toLowerCase();
    if (r.ok && r.status !== 204 && !type.includes('html') && !type.includes('json')) {
      const buffer = await r.arrayBuffer();
      if (buffer.byteLength > 0 && buffer.byteLength < 1000000)
        result = toDataUrl(type && type.startsWith('image/') ? type.split(';')[0] : 'image/x-icon', buffer);
    }
  } catch (e) { /* сайт недоступен — нет иконки */ }
  cache.set(url, result);
  return result;
}

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  (async () => {
    for (const url of msg.own || []) if (await tryIcon(url)) return reply({ icon: null, own: true }); // своя иконка рабочая
    for (const url of msg.candidates || []) {
      const icon = await tryIcon(url);
      if (icon) return reply({ icon });
    }
    reply({ icon: null });
  })();
  return true; // ответ придёт асинхронно
});

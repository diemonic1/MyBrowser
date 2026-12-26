using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Windows.Media;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Медиапанель Windows (громкость, «пауза», «дальше» над часами и на экране блокировки). Свою панель движка мы
/// выключаем (у него программа выглядит «неизвестным приложением»), а здесь показываем то, что играет на странице,
/// под именем и значком программы (AppIdentity). Кнопки управляют страницей: её обработчиками navigator.mediaSession,
/// а если их нет — самими &lt;video&gt;/&lt;audio&gt;. (Порт MediaControls WPF-версии.)
/// </summary>
public static class MediaControls
{
    /// <summary>Что известно о странице, которая может играть: сам движок страницы и подписи для панели.</summary>
    /// <param name="Hidden">Страница инкогнито: панель Windows видна всем, поэтому на ней ни названия, ни сайта, ни обложки.</param>
    public sealed record Source(CoreWebView2 Page, Func<string> Url, Func<string> Title, Func<string> Name, bool Hidden = false);

    /// <summary>Скрипт страницы: запоминает обработчики mediaSession и отдаёт, что играет.</summary>
    public const string PageScript = """
        (() => {
          if (window.__mbMedia) return;
          const h = {};
          window.__mbMedia = h;
          try {
            const ms = navigator.mediaSession;
            const orig = ms.setActionHandler.bind(ms);
            ms.setActionHandler = (a, f) => { h[a] = f; try { orig(a, f); } catch (e) { } };
          } catch (e) { }
          // Обработчики расширений (их мир отдельный) — через события страницы: Core/Extensions/Bridge/media.js.
          document.addEventListener('mb-media-set', (e) => {
            const [id, a, on] = String(e.detail).split('|');
            h[a] = on === '1' ? () => document.dispatchEvent(new CustomEvent('mb-media-run', { detail: id + '|' + a })) : null;
          });
          const media = () => [...document.querySelectorAll('video,audio')];
          window.__mbMediaAction = (a) => {
            try { if (typeof h[a] === 'function') { h[a]({ action: a }); return true; } } catch (e) { }
            const els = media();
            if (a === 'pause') { els.forEach((x) => { if (!x.paused) x.pause(); }); return true; }
            if (a === 'play') { const t = els.find((x) => x.currentTime > 0) || els[0]; if (t) t.play(); return true; }
            return false;
          };
          window.__mbMediaInfo = () => {
            const m = navigator.mediaSession && navigator.mediaSession.metadata;
            const art = m && m.artwork && m.artwork.length ? m.artwork[m.artwork.length - 1].src : '';
            return JSON.stringify({
              title: (m && m.title) || '', artist: (m && m.artist) || '', album: (m && m.album) || '', art,
              doc: document.title, next: typeof h.nexttrack === 'function', prev: typeof h.previoustrack === 'function',
              playing: media().some((x) => !x.paused),
            });
          };
        })();
        """;

    private static SystemMediaTransportControls? _smtc;
    private static Source? _page;
    private static string _lastInfo = "";
    private static DispatcherQueueTimer? _poll;

    /// <summary>Идёт обновление: следующий тик или событие не запускают второе параллельно, а просят повторить после.</summary>
    private static bool _busy, _again;

    /// <summary>Привязывает медиапанель к скрытому окну (один раз, в потоке интерфейса).</summary>
    public static void Init()
    {
        if (_smtc != null) return;
        try
        {
            var hwnd = SystemWindow.Handle;
            AppIdentity.SetWindowAppId(hwnd);
            _smtc = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
            _smtc.IsEnabled = false;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.ButtonPressed += (_, e) => UiThread.Post(() => Pressed(e.Button));
            _poll = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _poll.Interval = TimeSpan.FromSeconds(1.5);
            _poll.Tick += async (_, _) =>
            {
                try { await RefreshAsync(); }
                catch (Exception ex) { Journal.Log(ex); }
            };
        }
        catch (Exception ex)
        {
            _smtc = null;
            Journal.Log(new Exception($"Медиапанель Windows недоступна (окно 0x{SystemWindow.Handle:X}): " + ex.Message, ex));
        }
    }

    /// <summary>Подключает страницу. Скрипт ставится на каждую новую загрузку страницы.</summary>
    public static async Task AttachAsync(Source source)
    {
        if (_smtc == null) return;
        var cw = source.Page;
        cw.IsDocumentPlayingAudioChanged += async (_, _) =>
        {
            try
            {
                if (cw.IsDocumentPlayingAudio) _page = source;
                if (_page == source) await RefreshAsync();
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(PageScript); }
        catch { /* страницу закрыли */ }
    }

    /// <summary>Страницу закрыли или выгрузили.</summary>
    public static void Detach(CoreWebView2? page)
    {
        if (_page == null || page == null || _page.Page != page) return;
        _page = null;
        Hide();
    }

    private static void Hide()
    {
        _poll?.Stop();
        _lastInfo = "";
        if (_smtc == null) return;
        _smtc.IsEnabled = false;
        _smtc.DisplayUpdater.ClearAll();
        _smtc.DisplayUpdater.Update();
    }

    private static async Task RefreshAsync()
    {
        if (_busy) { _again = true; return; }
        _busy = true;
        try
        {
            do
            {
                _again = false;
                await RefreshOnceAsync();
            } while (_again);
        }
        finally { _busy = false; }
    }

    private static async Task RefreshOnceAsync()
    {
        if (_smtc == null) return;
        var page = _page;
        if (page == null) { Hide(); return; }
        var cw = page.Page;

        string json;
        try
        {
            json = await cw.ExecuteScriptAsync("window.__mbMediaInfo ? window.__mbMediaInfo() : ''");
            json = JsonSerializer.Deserialize<string>(json) ?? "";
        }
        catch { json = ""; }
        if (_page != page) return;

        bool playing;
        try { playing = cw.IsDocumentPlayingAudio; } catch { Detach(cw); return; }
        Info info;
        try { info = json.Length > 0 ? JsonSerializer.Deserialize<Info>(json) ?? new Info() : new Info(); }
        catch { info = new Info(); }
        playing |= info.playing;

        _smtc.IsEnabled = true;
        _smtc.PlaybackStatus = playing ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
        _smtc.IsNextEnabled = info.next;
        _smtc.IsPreviousEnabled = info.prev;
        // Опрашиваем, только пока играет: на паузе панель стоит как есть, а возобновление звука
        // приходит событием IsDocumentPlayingAudioChanged (или нажатием «play» на самой панели).
        if (playing) _poll?.Start();
        else _poll?.Stop();

        var key = page.Hidden ? "incognito" : json + "|" + page.Url();
        if (key == _lastInfo) return;
        _lastInfo = key;
        var d = _smtc.DisplayUpdater;
        d.Type = MediaPlaybackType.Music;
        if (page.Hidden)
        {
            (d.MusicProperties.Title, d.MusicProperties.Artist, d.MusicProperties.AlbumTitle, d.Thumbnail) = (MainWindow.IncognitoTitle, "", "", null);
            d.Update();
            return;
        }
        var title = info.title.Length > 0 ? info.title : info.doc.Length > 0 ? info.doc : page.Title();
        d.MusicProperties.Title = title ?? "";
        d.MusicProperties.Artist = info.artist.Length > 0 ? info.artist : page.Name();
        d.MusicProperties.AlbumTitle = info.album;
        RandomAccessStreamReference? thumb;
        try { thumb = await ThumbnailAsync(info.art, cw); } catch { thumb = null; }
        if (_page != page || _lastInfo != key) return; // пока готовилась обложка, сменилась страница или трек
        d.Thumbnail = thumb;
        d.Update();
    }

    /// <summary>Обложка: картинка из mediaSession (https) или значок сайта.</summary>
    private static async Task<RandomAccessStreamReference?> ThumbnailAsync(string art, CoreWebView2 cw)
    {
        if (Uri.TryCreate(art, UriKind.Absolute, out var u) && u.Scheme == "https") return RandomAccessStreamReference.CreateFromUri(u);
        var icon = await cw.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
        return icon == null || icon.Size == 0 ? null : RandomAccessStreamReference.CreateFromStream(icon);
    }

    private static async void Pressed(SystemMediaTransportControlsButton button)
    {
        var cw = _page?.Page;
        if (cw == null) return;
        var action = button switch
        {
            SystemMediaTransportControlsButton.Play => "play",
            SystemMediaTransportControlsButton.Pause or SystemMediaTransportControlsButton.Stop => "pause",
            SystemMediaTransportControlsButton.Next => "nexttrack",
            SystemMediaTransportControlsButton.Previous => "previoustrack",
            _ => null,
        };
        if (action == null) return;
        try { await cw.ExecuteScriptAsync($"window.__mbMediaAction && window.__mbMediaAction('{action}')"); }
        catch { /* страница закрыта */ }
        await Task.Delay(300);
        try { await RefreshAsync(); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private sealed class Info
    {
        public string title { get; set; } = "";
        public string artist { get; set; } = "";
        public string album { get; set; } = "";
        public string art { get; set; } = "";
        public string doc { get; set; } = "";
        public bool next { get; set; }
        public bool prev { get; set; }
        public bool playing { get; set; }
    }
}

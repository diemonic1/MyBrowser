using System.IO;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Windows.Media;
using Windows.Storage.Streams;

namespace MyBrowser;

/// <summary>
/// Медиапанель Windows (громкость, «пауза», «дальше» над часами и на экране блокировки). Свою панель движка мы
/// выключаем (у него программа выглядит «неизвестным приложением»), а здесь показываем то, что играет на странице,
/// под именем и значком программы (AppIdentity). Кнопки управляют страницей: её обработчиками navigator.mediaSession,
/// а если их нет — самими &lt;video&gt;/&lt;audio&gt;.
/// </summary>
public static class MediaControls
{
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
    private static HwndSource? _window;
    private static PageHost? _page;
    private static Func<PageHost, string>? _sourceName;
    private static string _lastInfo = "";
    private static readonly DispatcherTimer Poll = new() { Interval = TimeSpan.FromSeconds(1.5) };

    /// <summary>Идёт обновление: следующий тик или событие не запускают второе параллельно, а просят повторить после.</summary>
    private static bool _busy, _again;

    static MediaControls() => Poll.Tick += async (_, _) =>
    {
        try { await RefreshAsync(); }
        catch (Exception ex) { App.Log(ex); }
    };

    /// <summary>Создаёт скрытое окно медиапанели. <paramref name="sourceName"/> — подпись страницы (сайт или приложение).</summary>
    public static void Init(Func<PageHost, string> sourceName)
    {
        if (_smtc != null) return;
        _sourceName = sourceName;
        try
        {
            _window = new HwndSource(new HwndSourceParameters("MyBrowser media") { Width = 0, Height = 0, WindowStyle = 0 });
            AppIdentity.SetWindowAppId(_window.Handle);
            _smtc = SystemMediaTransportControlsInterop.GetForWindow(_window.Handle);
            _smtc.IsEnabled = false;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.ButtonPressed += (_, e) => _window.Dispatcher.BeginInvoke(() => Pressed(e.Button));
        }
        catch (Exception ex)
        {
            _smtc = null;
            App.Log(new Exception("Медиапанель Windows недоступна: " + ex.Message, ex));
        }
    }

    /// <summary>Подключает страницу (из WireAsync).</summary>
    public static async Task AttachAsync(PageHost host, CoreWebView2 cw)
    {
        if (_smtc == null) return;
        cw.IsDocumentPlayingAudioChanged += async (_, _) =>
        {
            try
            {
                if (cw.IsDocumentPlayingAudio) _page = host;
                if (_page == host) await RefreshAsync();
            }
            catch (Exception ex) { App.Log(ex); }
        };
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(PageScript); }
        catch { /* страницу закрыли */ }
    }

    /// <summary>Страницу закрыли или выгрузили.</summary>
    public static void Detach(PageHost host)
    {
        if (_page != host) return;
        _page = null;
        Hide();
    }

    private static void Hide()
    {
        Poll.Stop();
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
        CoreWebView2? cw = null;
        try { cw = page?.View.CoreWebView2; } catch { /* закрыта */ }
        if (page == null || cw == null) { _page = null; Hide(); return; }

        string json;
        try
        {
            json = await cw.ExecuteScriptAsync("window.__mbMediaInfo ? window.__mbMediaInfo() : ''");
            json = JsonSerializer.Deserialize<string>(json) ?? "";
        }
        catch { json = ""; }
        if (_page != page) return;

        bool playing;
        try { playing = cw.IsDocumentPlayingAudio; } catch { Detach(page); return; }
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
        if (playing) Poll.Start();
        else Poll.Stop();

        var key = json + "|" + page.Url;
        if (key == _lastInfo) return;
        _lastInfo = key;
        var d = _smtc.DisplayUpdater;
        d.Type = MediaPlaybackType.Music;
        var title = info.title.Length > 0 ? info.title : info.doc.Length > 0 ? info.doc : page.Title;
        d.MusicProperties.Title = title ?? "";
        d.MusicProperties.Artist = info.artist.Length > 0 ? info.artist : _sourceName?.Invoke(page) ?? "";
        d.MusicProperties.AlbumTitle = info.album;
        RandomAccessStreamReference? thumb;
        try { thumb = await ThumbnailAsync(info.art, page); } catch { thumb = null; }
        if (_page != page || _lastInfo != key) return; // пока готовилась обложка, сменилась страница или трек
        d.Thumbnail = thumb;
        d.Update();
    }

    /// <summary>Обложка: картинка из mediaSession (https) или значок сайта.</summary>
    private static async Task<RandomAccessStreamReference?> ThumbnailAsync(string art, PageHost page)
    {
        if (Uri.TryCreate(art, UriKind.Absolute, out var u) && u.Scheme == "https") return RandomAccessStreamReference.CreateFromUri(u);
        if (page.Icon is not BitmapSource icon) return null;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(icon));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(ms.ToArray());
            await writer.StoreAsync();
            writer.DetachStream();
        }
        return RandomAccessStreamReference.CreateFromStream(stream);
    }

    private static async void Pressed(SystemMediaTransportControlsButton button)
    {
        var page = _page;
        CoreWebView2? cw = null;
        try { cw = page?.View.CoreWebView2; } catch { /* закрыта */ }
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
        catch (Exception ex) { App.Log(ex); }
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

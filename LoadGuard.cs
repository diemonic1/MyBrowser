using System.Net.NetworkInformation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// Сторож загрузки страницы приложения: пустая страница, которая зависла посреди загрузки, перезагружается сама.
///
/// После включения компьютера программа из автозапуска открывает приложения «загружать сразу», когда сеть (DNS, VPN) ещё
/// не работает как следует. Запрос может повиснуть: движок не сообщает ни об успехе, ни об ошибке, поэтому повтор по
/// <see cref="Site.LoadFailed"/> не срабатывает, а в попапе остаётся тёмный пустой экран. Второй случай — страница
/// «загрузилась», а её скрипт нет: тоже пусто, но это видно, только когда приложение открыто (спрятанная страница
/// имеет право ничего не рисовать).
/// Страницу, на которой хоть что-то есть, сторож не трогает.
/// </summary>
internal sealed class LoadGuard
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(3);
    /// <summary>Сколько ждать зависшую загрузку; с каждой попыткой дольше, но не больше минуты.</summary>
    private static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(15), StallMax = TimeSpan.FromSeconds(60);
    /// <summary>Сколько открытая и «загруженная» страница может оставаться пустой, и сколько раз её перезагружать.</summary>
    private static readonly TimeSpan BlankAfter = TimeSpan.FromSeconds(8);
    private const int BlankReloads = 3;

    /// <summary>На странице ничего не видно: ни текста, ни картинок, ни полей (теневые деревья считаем содержимым).</summary>
    private const string BlankScript = """
        (() => {
          const b = document.body;
          if (!b) return true;
          if ((b.innerText || '').trim()) return false;
          for (const e of b.querySelectorAll('*')) {
            if (e.shadowRoot) return false;
            if (/^(img|svg|canvas|video|iframe|embed|object|input|textarea|button)$/i.test(e.tagName)) {
              const r = e.getBoundingClientRect();
              if (r.width > 0 && r.height > 0) return false;
            }
          }
          return true;
        })()
        """;

    private readonly Site _site;
    private readonly WebView2 _view;
    private readonly DispatcherQueueTimer _timer;
    private ulong _navigation;
    private bool _loading, _done, _checking;
    private int _stalls, _blanks;
    private DateTime _startedAt = DateTime.UtcNow;
    private DateTime? _visibleSince;

    private LoadGuard(Site site, WebView2 view)
    {
        _site = site;
        _view = view;
        _timer = view.DispatcherQueue.CreateTimer();
        _timer.Interval = Every;
        _timer.Tick += async (_, _) => await CheckAsync();
        view.CoreWebView2.NavigationStarting += (_, e) =>
        {
            _navigation = e.NavigationId;
            _loading = true;
            _done = false;
            _startedAt = DateTime.UtcNow;
            _visibleSince = null;
            _timer.Start();
        };
        view.CoreWebView2.NavigationCompleted += (_, e) =>
        {
            if (e.NavigationId != _navigation) return; // прежняя загрузка, прерванная новой
            _loading = false;
            // Ошибку показывает сам движок, а повторяет MainWindow.RetryFailedApps.
            if (!e.IsSuccess) _done = true;
        };
    }

    /// <summary>Следить за страницей приложения (движок уже подключён, адрес ещё не открыт).</summary>
    public static void Watch(Site site, WebView2 view) => _ = new LoadGuard(site, view);

    private async Task CheckAsync()
    {
        if (_site.View != _view || _done) { _timer.Stop(); return; }
        if (_checking) return;
        var now = DateTime.UtcNow;
        bool stalled;
        if (_loading)
        {
            var wait = TimeSpan.FromSeconds(Math.Min(StallMax.TotalSeconds, StallAfter.TotalSeconds * (_stalls + 1)));
            if (now - _startedAt < wait) return;
            stalled = true;
        }
        else
        {
            if (!_site.IsInPopup) { _visibleSince = null; return; }
            if (now - (_visibleSince ??= now) < BlankAfter) return;
            stalled = false;
        }
        if (!NetworkInterface.GetIsNetworkAvailable()) return;

        _checking = true;
        try
        {
            var navigation = _navigation;
            var blank = await IsBlankAsync();
            if (_site.View != _view || navigation != _navigation) return; // пока проверяли, страница ушла дальше
            // Не ответила: зависшую загрузку повторяем, а загруженную (занята своим делом) не трогаем.
            if (!(blank ?? stalled))
            {
                if (blank == false) { _stalls = _blanks = 0; _done = true; }
                return;
            }
            if (!stalled && ++_blanks > BlankReloads) { _done = true; return; } // такая уж страница
            if (stalled) _stalls++;
            Journal.Log(new Exception($"{_site.Name}: страница пустая ({(stalled ? "загрузка зависла" : "загрузилась без содержимого")}) — перезагружаем"));
            _startedAt = now;
            _visibleSince = null;
            // Адрес ещё не открылся (страница пустая about:blank) — перезагружать нечего, открываем заново.
            var cw = _view.CoreWebView2;
            if (cw.Source is null or "" or "about:blank") cw.Navigate(_site.StartUrl);
            else cw.Reload();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _checking = false; }
    }

    /// <summary>Пустая ли страница; null — не ответила за 5 секунд.</summary>
    private async Task<bool?> IsBlankAsync()
    {
        var ask = _view.CoreWebView2.ExecuteScriptAsync(BlankScript).AsTask();
        if (await Task.WhenAny(ask, Task.Delay(TimeSpan.FromSeconds(5))) != ask) return null;
        return await ask switch { "true" => true, "false" => false, _ => null };
    }
}

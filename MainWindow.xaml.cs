using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

public partial class MainWindow : Window
{
    // Сочетания клавиш внутри страницы: WebView2 забирает клавиатуру себе, поэтому ловим их скриптом.
    private const string KeyScript = """
        (function () {
          if (window.top !== window) return;
          window.addEventListener('keydown', function (e) {
            if (!(e.ctrlKey || e.metaKey)) return;
            var k = (e.key || '').toLowerCase();
            if (k === 't' || k === 'w' || k === 'l' || k === 'tab') {
              e.preventDefault(); e.stopPropagation();
              window.chrome.webview.postMessage(k + '|' + (e.shiftKey ? 1 : 0));
            }
          }, true);
        })();
        """;

    // Иконки, которые страница объявляет сама: <link rel="icon">, apple-touch-icon.
    private const string IconScript = """
        (function () {
          var out = [];
          document.querySelectorAll('link[rel~="icon"], link[rel="apple-touch-icon"], link[rel="apple-touch-icon-precomposed"]')
            .forEach(function (l) {
              var size = 0;
              var m = (l.getAttribute('sizes') || '').match(/(\d+)x/);
              if (m) size = parseInt(m[1], 10);
              if (/apple/.test(l.rel)) size = Math.max(size, 180);
              if (l.href) out.push({ h: l.href, s: size });
            });
          return JSON.stringify(out);
        })();
        """;

    // Счётчик непрочитанных. Не все сервисы пишут его в заголовок: Telegram Web показывает его только
    // в интерфейсе и в navigator.setAppBadge. Скрипт берёт число со страницы и сообщает его браузеру;
    // -1 значит «не знаю», тогда остаётся счётчик из заголовка.
    private const string BadgeScript = """
        (function () {
          if (window.top !== window) return;
          var last = null, appBadge = -1;

          function send(n) {
            if (n === last) return;
            last = n;
            try { window.chrome.webview.postMessage('badge|' + n); } catch (e) {}
          }

          function num(el) {
            if (!el) return 0;
            var m = (el.textContent || '').replace(/\s/g, '').match(/^(\d+)(?:[.,](\d))?([KkКк])?\+?$/);
            if (!m) return 0;
            var n = parseInt(m[1], 10);
            if (m[3]) n = n * 1000 + (m[2] ? parseInt(m[2], 10) * 100 : 0);
            return n;
          }

          function telegram() {
            var tab = document.querySelector('#LeftColumn .TabList > :first-child');
            if (tab) return num(tab.querySelector('span'));
            var list = document.querySelector('#LeftColumn .chat-list');
            if (!list) return -1;
            var sum = 0;
            list.querySelectorAll('.ListItem.Chat .chat-badge-transition').forEach(function (b) { sum += num(b); });
            return sum;
          }

          function count() {
            var h = location.hostname;
            if (/(^|\.)telegram\.org$/.test(h) && location.pathname.indexOf('/a') === 0) {
              var t = telegram();
              if (t >= 0) return t;
            }
            return appBadge;
          }

          function tick() { try { send(count()); } catch (e) {} }

          try {
            navigator.setAppBadge = function (n) {
              appBadge = n === undefined ? 1 : Math.max(0, n | 0);
              tick();
              return Promise.resolve();
            };
            navigator.clearAppBadge = function () { appBadge = 0; tick(); return Promise.resolve(); };
          } catch (e) {}

          setInterval(tick, 2000);
        })();
        """;

    private const string BrowserArgs =
        "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows";

    private const string MainProfile = "main";

    private readonly ObservableCollection<PinnedSite> _sites = new();
    private readonly ObservableCollection<BrowserTab> _tabs = new();
    private readonly DispatcherTimer _dndTimer = new() { Interval = TimeSpan.FromSeconds(15) };

    private CoreWebView2Environment? _env;
    private PageHost? _active;
    private DateTime? _dndUntilUtc;

    private UiSettings _ui = new();
    private readonly TrayIcon _tray = new();
    private EdgeController? _edge;
    private bool _settingsWired;
    private bool _inTray;

    private bool _fullscreen;
    private WindowStyle _prevStyle;
    private WindowState _prevState;

    public MainWindow()
    {
        InitializeComponent();
        Dwm.Dark(this);
        Icon = TrayIcon.WindowIcon();

        SitesList.ItemsSource = _sites;
        TabsList.ItemsSource = _tabs;

        Loaded += async (_, _) => await StartAsync();
        PreviewKeyDown += OnPreviewKeyDown;

        AddressBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (AddressBox.IsKeyboardFocusWithin) return;
            e.Handled = true;
            AddressBox.Focus();
        };
        AddressBox.GotKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(AddressBox.SelectAll, DispatcherPriority.Input);
        AddressBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; NavigateFromAddress(); }
            else if (e.Key == Key.Escape) { e.Handled = true; UpdateAddress(true); _active?.View.Focus(); }
        };

        _dndTimer.Tick += (_, _) =>
        {
            if (_dndUntilUtc != null && _dndUntilUtc <= DateTime.UtcNow) SetDnd(null);
        };

        _tray.OpenRequested += () => ShowFromTray(null);
        _tray.SettingsRequested += OpenSettings;
        _tray.ExitRequested += Close;
        Closed += (_, _) =>
        {
            _edge?.Shutdown();
            _tray.Dispose();
        };
    }

    // ───────────────────────────── запуск ─────────────────────────────

    private async Task StartAsync()
    {
        try
        {
            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyBrowser", "WebView2");
            var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = BrowserArgs };
            _env = await CoreWebView2Environment.CreateAsync(null, userData, options);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось запустить WebView2 (нужен Microsoft Edge WebView2 Runtime).\n\n" + ex.Message,
                "MyBrowser", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
            return;
        }

        var firstRun = !Store.Exists;
        var config = firstRun ? DefaultConfig() : Store.Load();
        if (firstRun) Store.Save(config);

        if (config.DndUntilUtc is { } until && until > DateTime.UtcNow) _dndUntilUtc = until;
        _ui = config.Ui ?? new UiSettings();
        ApplySidebarScale();
        _dndTimer.Start();
        UpdateBell();

        foreach (var sc in config.Sites) AddSiteInternal(sc);

        _edge = new EdgeController(_sites, () => _inTray, TakeView, ClosedByCross, ShowFromTray);
        _edge.PopupPlaceChanged += SaveConfig;
        _edge.Apply(_ui);
        if (Environment.GetCommandLineArgs().Contains("--selftest") && _sites.FirstOrDefault() is { } testSite)
            Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(6000);
                _edge.SelfTest(testSite);
                await Task.Delay(6000);
                var log = Path.Combine(Store.Dir, "selftest.log");
                try
                {
                    OpenSettings();
                    foreach (var item in SettingsPage.Nav.Children.OfType<RadioButton>())
                    {
                        item.IsChecked = true;
                        await Task.Delay(300);
                        File.AppendAllText(log, $"настройки: «{item.Content}» — строк {SettingsPage.Body.Children.Count}" + Environment.NewLine);
                    }
                    CloseSettings();
                    File.AppendAllText(log, $"настройки закрыты, страницы видны: {ContentHost.Visibility}" + Environment.NewLine);
                }
                catch (Exception ex) { File.AppendAllText(log, "ОШИБКА настроек: " + ex + Environment.NewLine); }
            });

        await OpenNewTabAsync();
    }

    private static AppConfig DefaultConfig()
    {
        string[] names = { "ChatGPT", "Telegram", "VK", "Discord", "Gmail" };
        var config = new AppConfig();
        foreach (var name in names)
        {
            var entry = Catalog.All.First(e => e.Name == name);
            config.Sites.Add(new SiteConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Url = entry.Url,
                Name = entry.Name,
                IconUrl = entry.IconUrl,
            });
        }
        return config;
    }

    private void SaveConfig() => Store.Save(new AppConfig
    {
        Sites = _sites.Select(s => new SiteConfig
        {
            Id = s.Id, Url = s.StartUrl, Name = s.Name, IconUrl = s.IconOverride,
            Preload = s.Preload, KeepAlive = s.KeepAlive, Popup = s.Popup,
        }).ToList(),
        DndUntilUtc = _dndUntilUtc,
        Ui = _ui,
    });

    // ───────────────────────────── страницы ─────────────────────────────

    private void Attach(PageHost host)
    {
        host.View.Visibility = Visibility.Collapsed;
        host.View.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x12, 0x12, 0x14);
        ContentHost.Children.Add(host.View);
    }

    private void Detach(PageHost host)
    {
        if (host is PinnedSite site) _edge?.Release(site);
        ContentHost.Children.Remove(host.View);
        host.View.Dispose();
    }

    /// <summary>Создаёт WebView2 в своём профиле (отдельные куки и хранилище) и подключает события.</summary>
    private async Task InitAsync(PageHost host, string? url)
    {
        try
        {
            var options = _env!.CreateCoreWebView2ControllerOptions();
            options.ProfileName = host.ProfileName;
            await host.View.EnsureCoreWebView2Async(_env, options);
            await WireAsync(host);
            if (url != null) host.View.CoreWebView2.Navigate(url);
        }
        catch (Exception ex)
        {
            host.Title = "Ошибка: " + ex.Message;
        }
    }

    private async Task WireAsync(PageHost host)
    {
        var cw = host.View.CoreWebView2;

        // User-Agent без «Edg/»: иначе Google на главной предлагает «Выбирайте Chrome», а часть сайтов ведёт себя иначе.
        cw.Settings.UserAgent = System.Text.RegularExpressions.Regex.Replace(cw.Settings.UserAgent, @"\s+Edg/[\d.]+", "");

        cw.DocumentTitleChanged += (_, _) =>
        {
            host.Title = cw.DocumentTitle;
            if (host is PinnedSite site)
            {
                site.TitleBadge = BadgeParser.Parse(cw.DocumentTitle);
                site.UpdateBadge();
                UpdateTrayBadge();
            }
        };

        cw.SourceChanged += (_, _) => OnSource(host, cw.Source);
        cw.FaviconChanged += async (_, _) => await OnFaviconAsync(host, cw);

        cw.NavigationStarting += (_, _) =>
        {
            host.IsLoading = true;
            if (host == _active) UpdateNav();
        };
        cw.NavigationCompleted += (_, e) =>
        {
            host.IsLoading = false;
            if (host == _active) UpdateNav();
            if (host is PinnedSite site && e.IsSuccess) _ = RefreshSiteIconAsync(site);
        };
        cw.HistoryChanged += (_, _) => { if (host == _active) UpdateNav(); };

        cw.NewWindowRequested += (_, e) => OnNewWindow(host, e);
        cw.ContainsFullScreenElementChanged += (_, _) => OnFullScreen(host, cw.ContainsFullScreenElement);
        cw.WebMessageReceived += (_, e) => OnWebMessage(host, e);

        // «Не беспокоить»: показ уведомлений подавляем, счётчики на иконках продолжают считать.
        cw.NotificationReceived += (_, e) => { if (IsDnd) e.Handled = true; };
        if (host is PinnedSite) cw.IsMuted = IsDnd;

        await cw.AddScriptToExecuteOnDocumentCreatedAsync(KeyScript);
        if (host is PinnedSite) await cw.AddScriptToExecuteOnDocumentCreatedAsync(BadgeScript);
    }

    private void OnSource(PageHost host, string uri)
    {
        host.Url = uri;

        // Страница «Новая вкладка» перестаёт быть ею, как только ушла с главной Google.
        if (host is BrowserTab { IsNewTab: true } tab
            && !string.IsNullOrEmpty(uri) && uri != "about:blank" && !UrlUtil.IsGoogleHome(uri))
        {
            tab.IsNewTab = false;
        }

        if (host == _active) UpdateAddress();
    }

    private async Task OnFaviconAsync(PageHost host, CoreWebView2 cw)
    {
        try
        {
            if (string.IsNullOrEmpty(cw.FaviconUri)) return;
            using var stream = await cw.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream == null) return;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (bytes.Length == 0) return;

            var image = IconService.Decode(bytes);
            // Логотип получше, найденный Nexus-способом, не затираем маленьким favicon.
            if (host is PinnedSite && image.PixelWidth <= host.IconWidth) return;

            host.Icon = image;
            host.IconWidth = image.PixelWidth;
            if (host is PinnedSite site) File.WriteAllBytes(Store.IconPath(site.Id), bytes);
        }
        catch { /* иконка необязательна */ }
    }

    /// <summary>Ищет настоящий логотип у самого сайта, пока у сервиса только крохотный favicon.</summary>
    private async Task RefreshSiteIconAsync(PinnedSite site)
    {
        if (site.IconWidth >= 128 || site.IconAttempts >= 3) return;
        site.IconAttempts++;

        try
        {
            var declared = new List<string>();
            var cw = site.View.CoreWebView2;
            if (cw != null)
            {
                var raw = await cw.ExecuteScriptAsync(IconScript);
                var json = JsonSerializer.Deserialize<string>(raw);
                if (!string.IsNullOrEmpty(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    declared = doc.RootElement.EnumerateArray()
                        .Select(el => (Url: el.GetProperty("h").GetString() ?? "", Size: el.GetProperty("s").GetInt32()))
                        .Where(x => x.Url.Length > 0)
                        .OrderByDescending(x => x.Size)
                        .Select(x => x.Url)
                        .ToList();
                }
            }

            var result = await IconService.FetchBestAsync(site.StartUrl, declared, site.IconOverride);
            if (result == null || result.Width <= site.IconWidth) return;

            site.Icon = IconService.Decode(result.Png);
            site.IconWidth = result.Width;
            File.WriteAllBytes(Store.IconPath(site.Id), result.Png);
        }
        catch { /* логотип не нашёлся — останется то, что есть */ }
    }

    private async void OnNewWindow(PageHost source, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Ссылки target=_blank и window.open открываем во вкладке; окно наследует профиль,
        // иначе вход через всплывающее окно (OAuth) не дойдёт до страницы-родителя.
        var deferral = e.GetDeferral();
        try
        {
            var tab = CreateTab(source.ProfileName, insertAfter: _active as BrowserTab);
            if (e.IsUserInitiated) Activate(tab);

            var options = _env!.CreateCoreWebView2ControllerOptions();
            options.ProfileName = tab.ProfileName;
            await tab.View.EnsureCoreWebView2Async(_env, options);
            await WireAsync(tab);
            e.NewWindow = tab.View.CoreWebView2;
        }
        catch
        {
            e.Handled = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ───────────────────────────── вкладки ─────────────────────────────

    private BrowserTab CreateTab(string profile = MainProfile, bool isNew = false, BrowserTab? insertAfter = null)
    {
        var tab = new BrowserTab { ProfileName = profile, IsNewTab = isNew };
        Attach(tab);

        var index = insertAfter != null ? _tabs.IndexOf(insertAfter) : -1;
        if (index >= 0) _tabs.Insert(index + 1, tab);
        else _tabs.Add(tab);
        return tab;
    }

    /// <summary>«Новая вкладка» может быть только одна: повторный вызов переключает на уже открытую.</summary>
    private async Task OpenNewTabAsync()
    {
        var existing = _tabs.FirstOrDefault(t => t.IsNewTab);
        if (existing != null)
        {
            Activate(existing, focusView: false);
            FocusAddress();
            return;
        }

        var tab = CreateTab(isNew: true);
        Activate(tab, focusView: false);
        FocusAddress();
        await InitAsync(tab, "https://www.google.com/");
    }

    private void OpenUrlInNewTab(string url)
    {
        var tab = CreateTab(insertAfter: _active as BrowserTab);
        Activate(tab);
        _ = InitAsync(tab, url);
    }

    private void CloseTab(BrowserTab tab)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;

        var wasActive = _active == tab;
        _tabs.RemoveAt(index);
        if (wasActive) _active = null;
        Detach(tab);

        if (!wasActive) return;
        if (_tabs.Count > 0) Activate(_tabs[Math.Min(index, _tabs.Count - 1)]);
        else _ = OpenNewTabAsync(); // последнюю вкладку закрыть нельзя: браузер не закрывается, а открывается «Новая вкладка»
    }

    private void CycleTab(int direction)
    {
        if (_tabs.Count == 0) return;
        var current = _active is BrowserTab t ? _tabs.IndexOf(t) : -1;
        var next = current < 0
            ? (direction > 0 ? 0 : _tabs.Count - 1)
            : (current + direction + _tabs.Count) % _tabs.Count;
        Activate(_tabs[next]);
    }

    private void Activate(PageHost? host, bool focusView = true)
    {
        if (focusView) CloseSettings(); // выбрали сайт или вкладку — настройки закрываются
        if (host is PinnedSite site)
        {
            EnsureLoaded(site);
            // Страница могла остаться в окне у края экрана: забираем её обратно в браузер.
            if (!ContentHost.Children.Contains(site.View))
            {
                _edge?.Release(site);
                ContentHost.Children.Add(site.View);
            }
        }
        _active = host;
        foreach (var s in _sites) s.IsActive = s == host;
        foreach (var t in _tabs) t.IsActive = t == host;
        foreach (var view in ContentHost.Children.OfType<WebView2>())
            view.Visibility = host != null && view == host.View ? Visibility.Visible : Visibility.Collapsed;

        UpdateAddress(true);
        UpdateNav();
        if (host != null && focusView) host.View.Focus();
    }

    // ───────────────────────────── адресная строка и навигация ─────────────────────────────

    private void UpdateAddress(bool force = false)
    {
        if (!force && AddressBox.IsKeyboardFocusWithin) return;
        AddressBox.Text = _active is null or BrowserTab { IsNewTab: true } ? "" : _active.Url;
    }

    private void UpdateNav()
    {
        var cw = _active?.View.CoreWebView2;
        BackButton.IsEnabled = cw?.CanGoBack ?? false;
        ForwardButton.IsEnabled = cw?.CanGoForward ?? false;
        var loading = _active?.IsLoading ?? false;
        ReloadButton.Content = loading ? "" : "";
        ReloadButton.ToolTip = loading ? "Остановить" : "Обновить";
    }

    private void NavigateFromAddress()
    {
        var text = AddressBox.Text.Trim();
        if (text.Length == 0) return;
        var url = UrlUtil.NormalizeAddress(text);

        if (_active is BrowserTab tab && tab.View.CoreWebView2 != null)
        {
            tab.View.CoreWebView2.Navigate(url);
            tab.View.Focus();
        }
        else
        {
            OpenUrlInNewTab(url); // активен сайт с панели: адрес открываем в отдельной вкладке
        }
    }

    private void FocusAddress()
    {
        AddressBox.Focus();
        Keyboard.Focus(AddressBox);
        AddressBox.SelectAll();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _active?.View.CoreWebView2?.GoBack();
    private void Forward_Click(object sender, RoutedEventArgs e) => _active?.View.CoreWebView2?.GoForward();

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        var cw = _active?.View.CoreWebView2;
        if (cw == null) return;
        if (_active!.IsLoading) cw.Stop(); else cw.Reload();
    }

    // ───────────────────────────── боковая панель ─────────────────────────────

    private PinnedSite AddSiteInternal(SiteConfig sc)
    {
        var site = new PinnedSite
        {
            Id = sc.Id,
            Name = sc.Name,
            StartUrl = sc.Url,
            Url = sc.Url,
            IconOverride = sc.IconUrl,
            ProfileName = "s_" + sc.Id, // отдельный профиль: куки и вход не смешиваются с другими сайтами
            Preload = sc.Preload,
            KeepAlive = sc.KeepAlive,
            Popup = sc.Popup,
        };

        var iconPath = Store.IconPath(sc.Id);
        if (File.Exists(iconPath))
        {
            try
            {
                var image = IconService.Decode(File.ReadAllBytes(iconPath));
                site.Icon = image;
                site.IconWidth = image.PixelWidth;
            }
            catch { /* битый файл: найдём заново */ }
        }

        if (IconService.Builtin(sc.Url) is { } builtin)
        {
            site.Icon = builtin;
            site.IconWidth = int.MaxValue; // favicon сайта её не заменит
        }

        _sites.Add(site);
        if (site.Preload) EnsureLoaded(site);
        return site;
    }

    /// <summary>Создаёт страницу сайта, если она ещё не загружена (или была выгружена из памяти).</summary>
    private void EnsureLoaded(PinnedSite site)
    {
        if (site.IsAlive || _env == null) return;
        site.IsAlive = true;
        site.Url = site.StartUrl;
        Attach(site);
        _ = InitAsync(site, site.StartUrl);
    }

    /// <summary>Выгружает страницу из памяти: процесс страницы закрывается, при следующем открытии она загрузится заново.</summary>
    private void Unload(PinnedSite site)
    {
        if (!site.IsAlive) return;
        site.IsAlive = false;
        site.IsLoading = false;
        _edge?.Release(site);
        var old = site.ResetView();
        ContentHost.Children.Remove(old);
        old.Dispose();
        site.TitleBadge = 0;
        site.ScriptBadge = -1;
        site.UpdateBadge();
        UpdateTrayBadge();
    }

    private void SitePreload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PinnedSite site) return;
        if (site.Preload) EnsureLoaded(site);
        SaveConfig();
    }

    private void SiteKeepAlive_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite) SaveConfig();
    }

    private void AddSite_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AddSiteWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultUrl == null) return;

        var sc = new SiteConfig
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = dialog.ResultUrl,
            Name = dialog.ResultName ?? UrlUtil.HostOf(dialog.ResultUrl),
            IconUrl = dialog.ResultIconUrl,
        };

        if (dialog.ResultIconPng != null)
        {
            try { File.WriteAllBytes(Store.IconPath(sc.Id), dialog.ResultIconPng); } catch { /* не критично */ }
        }

        var site = AddSiteInternal(sc);
        SaveConfig();
        Activate(site);
    }

    private void Site_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite site) Activate(site);
    }

    private void SiteReload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite site) site.View.CoreWebView2?.Reload();
    }

    private void SiteRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PinnedSite site) return;
        if (site.IsInPopup) _edge?.CloseAll();
        var wasActive = _active == site;

        // Профиль (куки и хранилище сайта) помечаем на удаление: данные сервиса не остаются на диске.
        try { site.View.CoreWebView2?.Profile.Delete(); } catch { /* не критично */ }

        _sites.Remove(site);
        UpdateTrayBadge();
        if (wasActive) _active = null;
        Detach(site);
        try { File.Delete(Store.IconPath(site.Id)); } catch { /* не критично */ }
        SaveConfig();

        if (!wasActive) return;
        if (_tabs.Count > 0) Activate(_tabs[0]); else _ = OpenNewTabAsync();
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Right };

        var reloadAll = new MenuItem { Header = "Перезагрузить все сайты" };
        reloadAll.Click += (_, _) => { foreach (var s in _sites) s.View.CoreWebView2?.Reload(); };

        var openData = new MenuItem { Header = "Открыть папку с данными" };
        openData.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Store.Dir);
                Process.Start(new ProcessStartInfo("explorer.exe", Store.Dir) { UseShellExecute = true });
            }
            catch { /* не критично */ }
        };

        var settings = new MenuItem { Header = "Настройки…" };
        settings.Click += (_, _) => OpenSettings();

        var toTray = new MenuItem { Header = "Свернуть в трей" };
        toTray.Click += (_, _) => MinimizeToTray();

        var exit = new MenuItem { Header = "Выход" };
        exit.Click += (_, _) => Close();

        menu.Items.Add(settings);
        menu.Items.Add(toTray);
        menu.Items.Add(reloadAll);
        menu.Items.Add(openData);
        menu.Items.Add(exit);
        menu.IsOpen = true;
    }

    // ───────────────────────────── трей, панель у края экрана, настройки ─────────────────────────────

    private void Tray_Click(object sender, RoutedEventArgs e) => MinimizeToTray();

    private void MinimizeToTray()
    {
        if (_fullscreen) return;
        _inTray = true;
        Hide();
    }

    /// <summary>Возвращает окно из трея; если передан сайт — сразу открывает его.</summary>
    private void ShowFromTray(PinnedSite? site)
    {
        _inTray = false;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;  // поднять поверх окон, даже если Windows не даёт перехватить фокус
        Topmost = false;
        if (site != null) Activate(site);
        // Пока окно было в трее, страницу выгрузили или она осталась в окне у края экрана.
        else if (_active is PinnedSite ps && (!ps.IsAlive || !ContentHost.Children.Contains(ps.View))) Activate(ps);
    }

    /// <summary>Забирает страницу сайта из окна браузера во всплывающее окно у края экрана.</summary>
    private void TakeView(PinnedSite site)
    {
        EnsureLoaded(site);
        ContentHost.Children.Remove(site.View);
    }

    /// <summary>
    /// Окно сервиса закрыли крестиком: если сайт не просили держать в памяти и он не открыт в браузере, выгружаем.
    /// Простое переключение между приложениями и щелчок мимо окна страницу не выгружают.
    /// </summary>
    private void ClosedByCross(PinnedSite site)
    {
        var shownInBrowser = IsVisible && !_inTray && site == _active;
        if (shownInBrowser) Activate(site, focusView: false); // вернуть страницу в браузер, где она открыта
        else if (!site.KeepAlive) Unload(site);
    }

    private void UpdateTrayBadge() => _tray.SetUnread(_sites.Sum(s => s.Badge));

    private void ApplySidebarScale()
    {
        // Иконки в боковой панели — один в один как на панели у края: те же размеры, расстояние, подсветка и счётчик.
        var tile = Math.Clamp(_ui.TileSize, 24, 96);
        var icon = Math.Clamp(_ui.IconSize, 12, 64);
        Resources["SidebarTile"] = tile;
        Resources["SidebarIcon"] = icon;
        Resources["SidebarHighlight"] = icon + 8;
        Resources["SidebarCell"] = tile + Math.Clamp(_ui.TileGap, 0, 40);
        var badge = Math.Clamp(_ui.BadgeSize, 10, 28);
        Resources["SidebarBadge"] = badge;
        Resources["SidebarBadgeRadius"] = new CornerRadius(badge / 2);
        Resources["SidebarBadgeFont"] = Math.Round(badge * 0.57, 1);
        Resources["SidebarBadgeBorder"] = new Thickness(badge >= 14 ? 1.5 : 1);
        var panel = EdgePanel.ParseColor(_ui.PanelColor, Color.FromRgb(0x1B, 0x1B, 0x1F));
        Resources["SidebarHoverBrush"] = new SolidColorBrush(EdgePanel.Lighten(panel, 22));
        Resources["SidebarActiveBrush"] = new SolidColorBrush(EdgePanel.Lighten(panel, 40));
        Resources["SidebarAlign"] = _ui.SidebarAlign switch
        {
            SidebarAlign.Top => VerticalAlignment.Top,
            SidebarAlign.Center => VerticalAlignment.Center,
            _ => VerticalAlignment.Bottom,
        };

        // Цвет и угол счётчика непрочитанных — те же, что у панели у края экрана.
        Resources["SidebarBadgeBrush"] = new SolidColorBrush(EdgePanel.ParseColor(_ui.BadgeColor, Color.FromRgb(0xE5, 0x48, 0x4D)));
        var (bh, bv, bm) = BadgeLayout.For(_ui.BadgeCorner, Math.Max(0, (tile - icon) / 2 - 6), 0);
        Resources["BadgeH"] = bh;
        Resources["BadgeV"] = bv;
        Resources["BadgeMargin"] = bm;

        Sidebar.Width = Math.Clamp(_ui.SidebarWidth, 44, 120);
        var k = Math.Clamp(_ui.SidebarScale, 0.5, 3);
        Sidebar.LayoutTransform = Math.Abs(k - 1) < 0.001 ? Transform.Identity : new ScaleTransform(k, k);
    }

    private bool SettingsOpen => SettingsPage.Visibility == Visibility.Visible;

    /// <summary>Открывает настройки страницей внутри окна браузера.</summary>
    private void OpenSettings()
    {
        if (!_settingsWired)
        {
            _settingsWired = true;
            SettingsPage.Changed += ui =>
            {
                _ui = ui;
                ApplySidebarScale();
                _edge?.Apply(_ui, preview: true);
                SaveConfig();
            };
            SettingsPage.ResetPopupsRequested += () =>
            {
                foreach (var s in _sites) s.Popup = null;
                SaveConfig();
            };
            SettingsPage.CloseRequested += CloseSettings;
        }

        if (!IsVisible || WindowState == WindowState.Minimized) ShowFromTray(null);
        SettingsPage.Load(_ui);
        // Страницы — отдельные окна поверх интерфейса: на время настроек их прячем.
        ContentHost.Visibility = Visibility.Hidden;
        SettingsPage.Visibility = Visibility.Visible;
        SettingsPage.Focus();
    }

    private void CloseSettings()
    {
        if (!SettingsOpen) return;
        SettingsPage.Visibility = Visibility.Collapsed;
        ContentHost.Visibility = Visibility.Visible;
        _active?.View.Focus();
    }

    // ───────────────────────────── «не беспокоить» ─────────────────────────────

    private bool IsDnd => _dndUntilUtc != null && _dndUntilUtc > DateTime.UtcNow;

    private void SetDnd(DateTime? untilUtc)
    {
        _dndUntilUtc = untilUtc;
        SaveConfig();

        // Звук сервисов глушим на время режима; счётчики на иконках продолжают считать.
        foreach (var s in _sites)
        {
            if (s.View.CoreWebView2 != null) s.View.CoreWebView2.IsMuted = IsDnd;
        }
        UpdateBell();
    }

    private void UpdateBell()
    {
        var on = IsDnd;
        BellPath.Fill = (Brush)FindResource(on ? "AccentBrush" : "MutedBrush");
        BellSlash.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        if (!on) DndButton.ToolTip = "Не беспокоить";
        else if (_dndUntilUtc == DateTime.MaxValue) DndButton.ToolTip = "Не беспокоить: пока не выключите";
        else DndButton.ToolTip = "Не беспокоить: до " + _dndUntilUtc!.Value.ToLocalTime().ToString("HH:mm");
    }

    private void Dnd_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = DndButton, Placement = PlacementMode.Right };

        void Add(string header, DateTime? until)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => SetDnd(until);
            menu.Items.Add(item);
        }

        var now = DateTime.Now;
        var morning = now.Hour < 9 ? now.Date.AddHours(9) : now.Date.AddDays(1).AddHours(9);

        Add("На 30 минут", DateTime.UtcNow.AddMinutes(30));
        Add("На 1 час", DateTime.UtcNow.AddHours(1));
        Add("До завтрашнего утра (9:00)", morning.ToUniversalTime());
        Add("Пока не выключу", DateTime.MaxValue);
        if (IsDnd) Add("Выключить режим", null);

        menu.IsOpen = true;
    }

    // ───────────────────────────── вкладки: обработчики ─────────────────────────────

    private void NewTab_Click(object sender, RoutedEventArgs e) => _ = OpenNewTabAsync();

    private void Tab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BrowserTab tab) Activate(tab);
    }

    private void Tab_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && (sender as FrameworkElement)?.DataContext is BrowserTab tab)
            CloseTab(tab);
    }

    private void TabClose_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BrowserTab tab) CloseTab(tab);
    }

    // ───────────────────────────── клавиатура ─────────────────────────────

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        string? key = e.Key switch
        {
            Key.T => "t",
            Key.W => "w",
            Key.L => "l",
            Key.Tab => "tab",
            _ => null,
        };
        if (key == null) return;

        e.Handled = true;
        Shortcut(key, shift);
    }

    private void OnWebMessage(PageHost host, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? message;
        try { message = e.TryGetWebMessageAsString(); } catch { return; }
        if (message == null) return;

        if (message.StartsWith("badge|"))
        {
            if (host is PinnedSite site && int.TryParse(message.AsSpan(6), out var n))
            {
                site.ScriptBadge = n;
                site.UpdateBadge();
                UpdateTrayBadge();
            }
            return;
        }

        if (host != _active) return;

        var parts = message.Split('|');
        Shortcut(parts[0], parts.Length > 1 && parts[1] == "1");
    }

    private void Shortcut(string key, bool shift)
    {
        switch (key)
        {
            case "t": _ = OpenNewTabAsync(); break;
            case "w": if (_active is BrowserTab tab) CloseTab(tab); break;
            case "l": FocusAddress(); break;
            case "tab": CycleTab(shift ? -1 : 1); break;
        }
    }

    // ───────────────────────────── полноэкранное видео ─────────────────────────────

    private void OnFullScreen(PageHost host, bool on)
    {
        if (host != _active) return;

        if (on && !_fullscreen)
        {
            _fullscreen = true;
            _prevStyle = WindowStyle;
            _prevState = WindowState;
            Sidebar.Visibility = TabBar.Visibility = ToolBar.Visibility = Visibility.Collapsed;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else if (!on && _fullscreen)
        {
            _fullscreen = false;
            Sidebar.Visibility = TabBar.Visibility = ToolBar.Visibility = Visibility.Visible;
            WindowStyle = _prevStyle;
            WindowState = _prevState;
        }
    }
}

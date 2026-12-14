using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Окно браузера: слева боковая панель с приложениями, сверху вкладки на одной строке с кнопками окна,
/// ниже панель адреса и страница. Понятия (приложение, боковая/всплывающая панель, попап) — см. словарь в Models.cs.
/// </summary>
public partial class MainWindow : Window, ISettingsHost
{
    // Иконки, которые страница объявляет сама: <link rel="icon">, apple-touch-icon.
    private const string IconScript = """
        (function () {
          var out = [];
          document.querySelectorAll('link[rel~="icon"], link[rel="apple-touch-icon"], link[rel="apple-touch-icon-precomposed"]')
            .forEach(function (l) {
              // Иконка для другой темы (media="(prefers-color-scheme: light)") — не та, что показывает сайт.
              try { if (l.media && !window.matchMedia(l.media).matches) return; } catch (e) {}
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

          // Telegram Web A сам считает непрочитанные так, как нужно: сообщения только в чатах с включёнными
          // уведомлениями (+ упоминания вас в отключённых) — и отдаёт это число в navigator.setAppBadge.
          // Его и берём. Запасной вариант — тот же счётчик на странице (.unread-count.active).
          // Счётчик вкладки папки «Все чаты» не годится: там число чатов, включая отключённые.
          function telegram() {
            if (appBadge >= 0) return appBadge;
            var el = document.querySelector('.unread-count.active');
            if (el) return num(el);
            return document.querySelector('#LeftColumn') ? 0 : -1;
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

    // Уведомления приложений. Notification API страницы подменяется своим: разрешение всегда есть, а каждое
    // уведомление уходит браузеру (вместе с аватаркой, переведённой в data:-адрес — у Telegram это blob-ссылки,
    // снаружи страницы их не прочитать). Щелчок по нашему уведомлению возвращается странице как click.
    // Уведомления через service worker (registration.showNotification) тоже идут сюда.
    private const string NotifyScript = """
        (function () {
          if (window.top !== window || window.__myBrowserNotify) return;
          window.__myBrowserNotify = true;
          var seq = 0, live = {};
          function post(m) { try { window.chrome.webview.postMessage(m); } catch (e) {} }
          function toData(url, cb) {
            if (!url) return cb('');
            if (/^data:/.test(url)) return cb(url);
            try {
              fetch(url).then(function (r) { return r.blob(); }).then(function (b) {
                if (!b || b.size > 400000) return cb('');
                var fr = new FileReader();
                fr.onload = function () { cb(String(fr.result || '')); };
                fr.onerror = function () { cb(''); };
                fr.readAsDataURL(b);
              }).catch(function () { cb(''); });
            } catch (e) { cb(''); }
          }
          function Note(title, options) {
            options = options || {};
            var self = this, id = ++seq;
            this.title = String(title == null ? '' : title);
            this.body = String(options.body || '');
            this.icon = options.icon || options.image || '';
            this.tag = options.tag || '';
            this.data = options.data;
            this.silent = !!options.silent;
            this.onclick = this.onclose = this.onshow = this.onerror = null;
            this._l = {};
            this._id = id;
            live[id] = this;
            toData(this.icon, function (icon) {
              post('notify|' + JSON.stringify({ id: id, title: self.title, body: self.body, icon: icon }));
            });
            setTimeout(function () { self._fire('show'); }, 0);
          }
          Note.prototype.addEventListener = function (t, f) { (this._l[t] = this._l[t] || []).push(f); };
          Note.prototype.removeEventListener = function (t, f) {
            var a = this._l[t]; if (!a) return; var i = a.indexOf(f); if (i >= 0) a.splice(i, 1);
          };
          Note.prototype.dispatchEvent = function (ev) { this._fire(ev && ev.type); return true; };
          Note.prototype._fire = function (t) {
            var self = this, ev = { type: t, target: this, currentTarget: this, preventDefault: function () {} };
            try { if (typeof this['on' + t] === 'function') this['on' + t](ev); } catch (e) {}
            (this._l[t] || []).slice().forEach(function (f) { try { f.call(self, ev); } catch (e) {} });
          };
          Note.prototype.close = function () {
            if (!live[this._id]) return;
            delete live[this._id];
            this._fire('close');
          };
          Note.permission = 'granted';
          Note.maxActions = 0;
          Note.requestPermission = function (cb) { if (typeof cb === 'function') cb('granted'); return Promise.resolve('granted'); };
          try { window.Notification = Note; } catch (e) {}
          try {
            if (navigator.permissions && navigator.permissions.query) {
              var q = navigator.permissions.query.bind(navigator.permissions);
              navigator.permissions.query = function (d) {
                if (d && d.name === 'notifications')
                  return Promise.resolve({ state: 'granted', status: 'granted', onchange: null,
                    addEventListener: function () {}, removeEventListener: function () {} });
                return q(d);
              };
            }
          } catch (e) {}
          try {
            if (window.ServiceWorkerRegistration) {
              ServiceWorkerRegistration.prototype.showNotification = function (title, options) {
                var n = new Note(title, options);
                n.onclick = function () { try { window.focus(); } catch (e) {} };
                return Promise.resolve();
              };
              ServiceWorkerRegistration.prototype.getNotifications = function () { return Promise.resolve([]); };
            }
          } catch (e) {}
          // Push в WebView2 не работает, а сайты, видя PushManager, отдают уведомление своему service worker
          // (так делает Telegram) — оно туда уходит и пропадает. Без PushManager они создают Notification на странице.
          try { delete window.PushManager; } catch (e) {}
          try { window.PushManager = undefined; } catch (e) {}
          // Запасной путь для Telegram: перехватываем его сообщение service worker'у «покажи уведомление».
          try {
            if (window.ServiceWorker && ServiceWorker.prototype.postMessage) {
              var swPost = ServiceWorker.prototype.postMessage;
              ServiceWorker.prototype.postMessage = function (msg) {
                if (msg && msg.type === 'showMessageNotification' && msg.payload) {
                  var p = msg.payload;
                  var n = new Note(p.title, { body: p.body, icon: p.icon, tag: p.tag });
                  n.onclick = function () {
                    try {
                      navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'focusMessage',
                        payload: { chatId: p.chatId, messageId: p.messageId, threadId: p.threadId } } }));
                    } catch (e) {}
                  };
                  return;
                }
                return swPost.apply(this, arguments);
              };
            }
          } catch (e) {}
          window.chrome.webview.addEventListener('message', function (e) {
            var m = String(e.data || '');
            if (m.indexOf('notifyclick|') === 0) {
              var n = live[parseInt(m.slice(12), 10)];
              if (n) { try { window.focus(); } catch (x) {} n._fire('click'); }
            }
          });
        })();
        """;

    /// <summary>Аргументы движка: общие + аппаратное ускорение (см. <see cref="Gpu"/>).</summary>
    private static string BrowserArgs => Gpu.BrowserArgs(BaseBrowserArgs);

    private const string BaseBrowserArgs =
        "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
        // Своя медиапанель движка показывала программу «неизвестным приложением» — вместо неё MediaControls.
        "--disable-features=HardwareMediaKeyHandling";

    /// <summary>Единый профиль браузера: вход в аккаунт работает и во вкладках, и в приложениях.</summary>
    private const string MainProfile = "main";

    // Общее для всех окон браузера (static): приложения и их страницы, браузерный движок, настройки, трей,
    // всплывающая панель, уведомления. У каждого окна свои: вкладки, стартовая вкладка, шапка и боковая панель
    // (она показывает те же приложения). См. MainWindow.Windows.cs.

    /// <summary>Основные приложения (боковая и всплывающая панели).</summary>
    private static readonly ObservableCollection<PinnedSite> _sites = new();
    /// <summary>Дополнительные приложения — за кнопкой «⋯».</summary>
    private static readonly ExtraApps _extra = new();
    private readonly ObservableCollection<BrowserTab> _tabs = new();
    private readonly DispatcherTimer _dndTimer = new() { Interval = TimeSpan.FromSeconds(15) };

    private static IEnumerable<PinnedSite> AllSites => _sites.Concat(_extra.Items);

    private static CoreWebView2Environment? _env;
    private PageHost? _active;
    private static DateTime? _dndUntilUtc;

    /// <summary>Стартовая вкладка в режиме «одна»: не рисуется как вкладка и никогда не выгружается.</summary>
    private BrowserTab? _home;
    private bool _homeReady;

    private static UiSettings _ui = new();
    private static AppConfig _startConfig = new();
    private static bool _firstRun;
    private static TrayIcon? _trayIcon;
    private static TrayIcon _tray => _trayIcon ??= new TrayIcon();
    private static EdgeController? _edge;
    private static Notifier? _notifier;
    private bool _settingsWired;
    private bool _inTray;
    /// <summary>Программу закрывают по-настоящему (пункт «Выход» в трее), а не крестиком окна.</summary>
    private bool _exiting;
    private WindowState _lastState = WindowState.Maximized;

    private bool _fullscreen;
    private WindowStyle _prevStyle;
    private WindowState _prevState;
    private Rect _prevBounds = Rect.Empty;
    /// <summary>Место окна до полноэкранного видео (обычное место и развёрнуто ли) — возвращается одним шагом.</summary>
    private Native.WINDOWPLACEMENT? _prevPlacement;

    private readonly HoverFlyout _sidebarFlyout;

    /// <summary>Основное окно браузера (его создаёт App): загружает настройки, приложения, трей и всплывающую панель.</summary>
    public MainWindow() : this(primary: true) { }

    /// <summary>Дополнительное окно браузера (см. MainWindow.Windows.cs): свои вкладки, всё остальное общее с основным.</summary>
    private MainWindow(bool primary)
    {
        _isPrimary = primary;
        InitializeComponent();
        Dwm.Dark(this);
        MaximizeFix.Attach(this, RootGrid);
        Icon = TrayIcon.WindowIcon();
        TrayIcon.ApplyWindowIcon(this);
        AllWindows.Add(this);

        if (primary)
        {
            _primaryWindow = this;
            _firstRun = !Store.Exists;
            _startConfig = _firstRun ? DefaultConfig() : Gpu.TakeLoadedConfig() ?? Store.Load(); // config.json уже прочитан в Gpu.Init
            _ui = _startConfig.Ui ?? new UiSettings();
            _startConfig.Ui = _ui;
            if (ProfileStore.Migrate(_startConfig) || _firstRun)
            {
                // Синхронизация закладок переехала в профиль — в общем файле её больше нет.
                _ui.BookmarkSync = BookmarkSyncInterval.Off;
                _ui.BookmarkSyncFile = null;
                _ui.BookmarkLastImportUtc = null;
                Store.Save(_startConfig);
            }
            _profiles = _startConfig.Profiles;
            _lastPlainId = _startConfig.LastPlainProfileId;
            _mainPlace = _startConfig.MainWindow;
            Theme.Apply(_ui);

            // Запуск свёрнутым в трей: окно создаётся (страницам нужен хозяин), но на экран не выходит.
            // Если в команде запуска указан монитор (--monitor, --window-per-monitor), окно показывается сразу.
            if (_ui.StartInTray && !LaunchArgs.ForcesShow)
            {
                ShowActivated = false;
                ShowInTaskbar = false;
                WindowState = WindowState.Minimized;
            }
            PlaceAtStartup();
        }

        SitesList.ItemsSource = _sites;
        ExtraList.ItemsSource = _extra.Items;
        MoreCell.DataContext = _extra;
        TabsList.ItemsSource = _tabs;
        _sidebarFlyout = new HoverFlyout(MoreCell, ExtraFlyout);
        MoreCell.MouseEnter += (_, _) => MoreHighlight.Background = (Brush)FindResource("SidebarHoverBrush");
        MoreCell.MouseLeave += (_, _) => MoreHighlight.Background = Brushes.Transparent;
        _extra.PropertyChanged += (_, _) => UpdateMoreCell();
        _tabs.CollectionChanged += (_, _) => UpdateTabStrip();
        TabArea.SizeChanged += (_, _) => UpdateTabWidth();
        TabsList.MouseMove += TabsList_MouseMove;
        TabsList.MouseLeftButtonUp += (_, _) => { DropTabOutside(); EndTabDrag(); };
        TabsList.LostMouseCapture += (_, _) => EndTabDrag();
        // «+» виден, только пока курсор над вкладками.
        TabStrip.MouseEnter += (_, _) => NewTabButton.Opacity = 1;
        TabStrip.MouseLeave += (_, _) => NewTabButton.Opacity = 0;

        Loaded += async (_, _) =>
        {
            if (_isPrimary)
            {
                // Медиапанель Windows — под именем и значком программы (свою панель движка выключает BrowserArgs).
                AppIdentity.Register();
                AudioSessions.Start(); // звук страниц в микшере громкости Windows — под именем и значком программы
                MediaControls.Init(page => page is PinnedSite s ? s.DisplayTitle : UrlUtil.HostOf(page.Url));
                await StartAsync();
            }
            else await StartSecondaryAsync();
        };
        Loaded += (_, _) => HookWindowMenu();
        if (primary)
        {
            LocationChanged += (_, _) => RememberPlace(save: false);
            SizeChanged += (_, _) => RememberPlace(save: false);
            StateChanged += (_, _) => RememberPlace(save: true);
        }
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseMove += OnSidebarDragMove;
        PreviewMouseLeftButtonUp += OnSidebarMouseUp;
        _holdTimer.Tick += (_, _) => StartSidebarDrag();
        StateChanged += OnStateChanged;

        // Щелчок в строку адреса: весь адрес сразу выделен — вырезать, скопировать или заменить.
        AddressBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (AddressBox.IsKeyboardFocusWithin) return;
            e.Handled = true;
            AddressBox.Focus();
            AddressBox.SelectAll();
        };
        AddressBox.GotKeyboardFocus += (_, _) =>
        {
            // Вне фокуса в строке только сайт (youtube.com) — в фокусе полный адрес. Набранное и не отправленное
            // (ушли в другое окно и вернулись) не трогаем.
            if (AddressBox.Text == _addressShort && _addressFull != _addressShort)
            {
                _suggestSetting = true;
                try { AddressBox.Text = _addressFull; } finally { _suggestSetting = false; }
            }
            UpdateAddressTitle();
            if (!_addressNoSelect)
            {
                AddressBox.SelectAll();
                Dispatcher.BeginInvoke(AddressBox.SelectAll, DispatcherPriority.Input);
            }
        };
        AddressBox.LostKeyboardFocus += (_, _) =>
        {
            // Адрес не меняли — снова только сайт и заголовок страницы по центру.
            if (AddressBox.Text == _addressFull) UpdateAddress(true);
            else UpdateAddressTitle();
        };
        AddressFrame.SizeChanged += (_, _) => UpdateAddressTitle();
        AddressBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; NavigateFromAddress(); }
            else if (e.Key == Key.Escape) { e.Handled = true; UpdateAddress(true); _active?.View.Focus(); }
        };
        InitSuggest();

        _dndTimer.Tick += (_, _) =>
        {
            if (_dndUntilUtc != null && _dndUntilUtc <= DateTime.UtcNow) SetDnd(null);
        };

        _tintTimer.Tick += async (_, _) => await SampleTintAsync();
        // Другой масштаб экрана — радиус скругления страницы в пикселях другой.
        DpiChanged += (_, _) => { if (_active?.View is { } v && ContentHost.Children.Contains(v)) ApplyContentCorner(v); };
        InitBookmarks();
        InitExtensions();
        InitDownloads();
        WindowButtons.SizeChanged += (_, _) => UpdateTopLayout();

        if (!primary)
        {
            Closed += (_, _) => OnSecondaryClosed();
            return;
        }
        _tray.SetVisible(!_ui.HideTrayIcon);
        _tray.OpenRequested += () => ShowFromTray(null);
        _tray.SettingsRequested += OpenSettings;
        _tray.ExitRequested += ExitApp;
        Closed += (_, _) =>
        {
            FlushSettingsSave();
            FlushSaves();
            _edge?.Shutdown();
            _notifier?.CloseAll();
            _tray.Dispose();
        };
    }

    // ───────────────────────────── запуск ─────────────────────────────

    private async Task StartAsync()
    {
        var config = _startConfig;

        // Файл настроек был испорчен и восстановлен — сказать, чтобы пропажа чего-то не была загадкой.
        if (Store.LoadProblem is { } problem)
            _ = Dispatcher.BeginInvoke(() => Dialogs.Info(IsVisible ? this : null, "Настройки восстановлены", problem), DispatcherPriority.ApplicationIdle);
        if (config.DndUntilUtc is { } until && until > DateTime.UtcNow) _dndUntilUtc = until;
        ApplySidebarScale();
        _dndTimer.Start();
        UpdateBell();

        _notifier = new Notifier(() => _ui, () => IsDnd, SetDnd);
        _notifier.HistoryChanged += () => { foreach (var w in AllWindows) w.UpdateHistoryEmpty(); RequestSave(); };
        HistoryList.ItemsSource = _notifier.History;
        UpdateHistoryEmpty();

        _edge = new EdgeController(_sites, _extra, () => _inTray, TakeView, ClosedByCross, ShowFromTray,
            () => (_sidebarWindow is { IsLoaded: true } sw && AllWindows.Contains(sw) ? sw : this).SidebarAnchor(),
            p => AllWindows.Any(w => w.SidebarContains(p)),
            p => AllWindows.Select(w => w.SidebarDragTarget(p)).FirstOrDefault(t => t != null));
        _edge.PopupPlaceChanged += RequestSave;
        EdgePanel.SiteMenuFill = FillSiteMenu;
        _edge.Apply(_ui);

        if (_ui.StartInTray && !LaunchArgs.ForcesShow)
        {
            _inTray = true;
            Hide();
            ShowInTaskbar = true;
            ShowActivated = true;
        }

        // Стартует последний профиль без пароля (профили с паролем не запоминаются — иначе было бы видно, где вы были).
        var start = _profiles.FirstOrDefault(p => p.Id == _lastPlainId && !p.HasPassword) ?? DefaultProfile;
        if (!await OpenAnyAsync(start, null) && (start.IsDefault || !await OpenAnyAsync(DefaultProfile, null)))
        {
            Dialogs.Info(null, "Не удалось запустить WebView2", "Нужен Microsoft Edge WebView2 Runtime.\n\nПодробности — в errors.log."); 
            _exiting = true;
            Close();
            return;
        }
        BackgroundRefresh();

        if (Environment.GetCommandLineArgs().Contains("--selftest") && _sites.FirstOrDefault() is { } testSite)
            _ = Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(6000);
                _edge.SelfTest(testSite);
                await Task.Delay(8000);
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

        _tintEnabled = true;
        UpdateTintTimer();
        WatchNetwork();
        ApplyLaunchArgsAfterStart();
    }

    private static AppConfig DefaultConfig()
    {
        string[] names = { "ChatGPT", "Telegram", "VK", "Discord", "Gmail" };
        var config = new AppConfig { Sites = new() };
        foreach (var name in names)
        {
            var entry = Catalog.All.First(e => e.Name == name);
            config.Sites!.Add(new SiteConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Url = entry.Url,
                Name = entry.Name,
                IconUrl = entry.IconUrl,
            });
        }
        return config;
    }

    private PinnedSite? FindSite(string? id) => id == null ? null : AllSites.FirstOrDefault(s => s.Id == id);

    // ───────────────────────────── страницы ─────────────────────────────

    private void Attach(PageHost host)
    {
        host.View.Visibility = Visibility.Collapsed;
        host.View.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x16, 0x16, 0x16);
        if (host.View.Parent == ContentHost) return;
        (host.View.Parent as Panel)?.Children.Remove(host.View); // страница фоновой вкладки — из скрытого окна (TabParking)
        ContentHost.Children.Add(host.View);
    }

    private void Detach(PageHost host)
    {
        UnregisterExtHost(host);
        MediaControls.Detach(host);
        if (host is PinnedSite site) _edge?.Release(site);
        ContentHost.Children.Remove(host.View);
        if (host.View.Parent is Panel parked) parked.Children.Remove(host.View); // фоновая вкладка, которую так и не открыли
        host.View.Dispose();
    }

    /// <summary>Создаёт WebView2 в общем профиле браузера и подключает события.</summary>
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
        try { _browserPid = (int)cw.BrowserProcessId; } catch { /* не важно */ }

        // User-Agent без «Edg/»: иначе Google на главной предлагает «Выбирайте Chrome», а часть сайтов ведёт себя иначе.
        cw.Settings.UserAgent = System.Text.RegularExpressions.Regex.Replace(cw.Settings.UserAgent, @"\s+Edg/[\d.]+", "");
        LinkStatus.Attach(host.View); // адрес ссылки под курсором — в цвет панелей, а не чёрный
        await SmoothScroll.AttachAsync(cw, _ui); // плавная прокрутка колесом (настройка «Прокрутка»)
        ScriptDialogs.Attach(host.View); // alert/confirm/prompt страницы — в оформлении программы

        cw.DocumentTitleChanged += (_, _) =>
        {
            host.Title = cw.DocumentTitle;
            _history.UpdateTitle(host.Url, cw.DocumentTitle);
            if (host is PinnedSite site)
            {
                site.TitleBadge = BadgeParser.Parse(cw.DocumentTitle);
                site.UpdateBadge();
                UpdateTrayBadge();
                WatchBadge(site);
            }
        };

        // Вкладку можно перетащить в другое окно: события страницы обрабатывает то окно, где она сейчас.
        MainWindow W() => WindowOf(host) ?? this;

        cw.SourceChanged += (_, _) => { var w = W(); w.OnSource(host, cw.Source); if (host == w._active) w.UpdateWindowTitle(); };
        cw.DocumentTitleChanged += (_, _) => { var w = W(); if (host == w._active) w.UpdateWindowTitle(); };
        cw.FaviconChanged += async (_, _) => await W().OnFaviconAsync(host, cw);

        cw.NavigationStarting += (_, e) => W().OnNavigationStarting(host, e);
        cw.NavigationCompleted += (_, e) => W().OnNavigationCompleted(host, e);
        cw.HistoryChanged += (_, _) => { var w = W(); if (host == w._active) w.UpdateNav(); };

        cw.NewWindowRequested += (_, e) => W().OnNewWindow(host, e);
        cw.ContainsFullScreenElementChanged += (_, _) => W().OnFullScreen(host, cw.ContainsFullScreenElement);
        cw.WebMessageReceived += (_, e) => W().OnWebMessage(host, e);
        cw.ContextMenuRequested += (_, e) => W().OnPageContextMenu(host, cw, e); // «Искать …» для выделенного текста
        if (host is BrowserTab audioTab) W().WireAudio(audioTab, cw); // динамик на вкладке, «отключить звук насовсем»

        // Уведомления обычных вкладок (у приложений Notification API подменён скриптом, см. NotifyScript).
        cw.NotificationReceived += (_, e) => W().OnTabNotification(host, e);
        if (host is PinnedSite) cw.IsMuted = IsDnd;

        await cw.AddScriptToExecuteOnDocumentCreatedAsync(KeyScript);
        await cw.AddScriptToExecuteOnDocumentCreatedAsync(SelectionScript); // лупа и «Копировать» над выделенным текстом
        if (host is PinnedSite)
        {
            await cw.AddScriptToExecuteOnDocumentCreatedAsync(BadgeScript);
            await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScript);
        }
        else await cw.AddScriptToExecuteOnDocumentCreatedAsync(StoreScript); // «Установить в MyBrowser» в Chrome Web Store
        WireDownloads(host, cw);
        _ = MediaControls.AttachAsync(host, cw);
        _ = RegisterExtHostAsync(host);
    }

    private void OnNavigationStarting(PageHost host, CoreWebView2NavigationStartingEventArgs e)
    {
        {
            // Стартовая вкладка («одна») всегда остаётся стартовой: переходы с неё открываются новыми вкладками.
            if (host == _home && _homeReady && !e.IsRedirected && !UrlUtil.IsStartPage(e.Uri, _ui.StartUrl))
            {
                e.Cancel = true;
                var target = e.Uri;
                Dispatcher.BeginInvoke(() => OpenUrlInNewTab(target));
                return;
            }
            // chrome://settings/siteData и edge://… — наши настройки, а не страница движка.
            if (UrlUtil.IsSettings(e.Uri))
            {
                e.Cancel = true;
                var target = e.Uri;
                Dispatcher.BeginInvoke(() => OpenSettings(target));
                return;
            }
            host.IsLoading = true;
            host.NotifyQuietUntilUtc = DateTime.MaxValue; // пока грузится — без уведомлений (см. OnNavigationCompleted)
            if (host == _active) UpdateNav();
            // Сами перешли по ссылке — загрузка начинается отсюда (перенаправления и переходы скриптом сайта не в счёт).
            if (e.IsUserInitiated && !e.IsRedirected) _openedFromBookmark.AddOrUpdate(host, e.Uri);
        }
    }

    private void OnNavigationCompleted(PageHost host, CoreWebView2NavigationCompletedEventArgs e)
    {
        host.IsLoading = false;
        // Ещё немного молчим после загрузки: сайт досылает уведомления о старых сообщениях — они только на счётчике.
        host.NotifyQuietUntilUtc = DateTime.UtcNow + Notifier.StartupQuiet;
        host.LoadFailed =!e.IsSuccess && IsNetworkError(e.WebErrorStatus);
        if (host == _home && e.IsSuccess) _homeReady = true;
        if (host is BrowserTab { IsNewTab: true } && e.IsSuccess) _startLoadedAt = DateTime.UtcNow;
        if (host == _active) { UpdateNav(); QueueTint(); }
        if (host is PinnedSite site && e.IsSuccess) _ = RefreshSiteIconAsync(site);
        // И для страниц с ответом-ошибкой (403 у страницы входа CreativeTree): страница показана, а иконки у неё нет.
        if (host is BrowserTab { IsNewTab: false } && (e.IsSuccess || e.HttpStatusCode > 0)
            && host.View.CoreWebView2 is { } iconView && SiteKey(iconView.Source) is { } key)
            _ = iconView.ExecuteScriptAsync(DomainIconScript + "('" + key + "')");
        if (e.IsSuccess) RecordHistory(host, host.Url);
    }

    /// <summary>
    /// Иконка для страниц без своей (как в Яндекс Браузере). Скрипт в самой странице проверяет, есть ли рабочая иконка
    /// (объявленная или /favicon.ico); если нет — favicon.ico основного домена и его www (store.epicgames.com → epicgames.com),
    /// а если и их нет — первая картинка-логотип на странице (вход CreativeTree, AssetVault). Найденное подключается
    /// как &lt;link rel=icon&gt;, и иконка приходит через FaviconChanged, как обычная.
    /// </summary>
    private const string DomainIconScript = """
        (function (key) {
          if (window.top !== window || window.__mbIcon) return;
          window.__mbIcon = 1;
          // Картинка по адресу: адрес, если загрузилась за 4 секунды, иначе null (сайт может не отвечать вовсе).
          function load(u) {
            return new Promise(function (res) {
              var done = false, i = new Image();
              function end(v) { if (!done) { done = true; clearTimeout(t); res(v); } }
              var t = setTimeout(function () { end(null); }, 4000);
              i.onload = function () { end(i.naturalWidth > 0 ? u : null); };
              i.onerror = function () { end(null); };
              i.src = u;
            });
          }
          function attach(u) {
            document.querySelectorAll('link[rel~="icon" i]').forEach(function (l) { l.remove(); });
            var l = document.createElement('link'); l.rel = 'icon'; l.href = u;
            (document.head || document.documentElement).appendChild(l);
          }
          // Первая картинка на странице, похожая на логотип (как берёт Яндекс): видимая, почти квадратная, 12–256 px.
          function pageLogo() {
            return new Promise(function (res) {
              var els = document.querySelectorAll('svg, img');
              for (var n = 0; n < els.length; n++) {
                var el = els[n], r = el.getBoundingClientRect();
                if (r.width < 12 || r.height < 12 || r.width > 256 || r.height > 256) continue;
                var k = r.width / r.height;
                if (k < 0.6 || k > 1.7) continue;
                var src;
                if (el.tagName.toLowerCase() === 'svg') {
                  var c = el.cloneNode(true);
                  c.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
                  if (!c.getAttribute('viewBox')) c.setAttribute('viewBox', '0 0 ' + r.width + ' ' + r.height);
                  c.setAttribute('width', '64'); c.setAttribute('height', '64');
                  c.style.color = getComputedStyle(el).color;
                  src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(new XMLSerializer().serializeToString(c));
                } else {
                  if (!el.complete || !el.naturalWidth) continue;
                  src = el.currentSrc || el.src;
                }
                var img = new Image();
                img.onload = function () {
                  try {
                    var cv = document.createElement('canvas'); cv.width = cv.height = 64;
                    cv.getContext('2d').drawImage(img, 0, 0, 64, 64);
                    res(cv.toDataURL('image/png'));
                  } catch (e) { res(src); } // картинка с другого сайта — ссылкой на неё
                };
                img.onerror = function () { res(null); };
                img.src = src;
                return;
              }
              res(null);
            });
          }
          setTimeout(function () {
            var own = document.querySelector('link[rel~="icon" i]');
            load(own ? own.href : location.origin + '/favicon.ico').then(function (ok) {
              if (ok) return;
              var list = ['https://' + key + '/favicon.ico', 'https://www.' + key + '/favicon.ico']
                .filter(function (u) { return u.indexOf('https://' + location.host + '/') !== 0; });
              Promise.all(list.map(load)).then(function (found) {
                var u = found.filter(Boolean)[0];
                if (u) { attach(u); return; }
                pageLogo().then(function (d) { if (d) attach(d); });
              });
            });
          }, 800);
        })
        """;

    private void OnSource(PageHost host, string uri)
    {
        host.Url = uri;

        // Стартовая вкладка («сколько угодно») перестаёт быть стартовой, как только с неё ушли.
        if (host is BrowserTab { IsNewTab: true } tab && tab != _home && !UrlUtil.IsStartPage(uri, _ui.StartUrl))
        {
            tab.IsNewTab = false;
            UpdateTabStrip();
            ApplyTint();
            UpdateTintTimer();
        }

        if (host == _active) UpdateAddress();
        // Одностраничные сайты меняют адрес без новой загрузки — во вкладках это тоже посещение.
        if (host is BrowserTab && host != _home) RecordHistory(host, uri);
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

            // Пока иконка грузилась, профиль могли сменить — в чужие файлы её не пишем.
            if (host is PinnedSite owner && !AllSites.Contains(owner) || host is BrowserTab t && WindowOf(t) == null) return;
            var image = IconService.Decode(bytes);
            // Логотип получше, найденный Nexus-способом, не затираем маленьким favicon.
            if (host is PinnedSite && image.PixelWidth <= host.IconWidth) return;

            host.Icon = image;
            host.IconWidth = image.PixelWidth;
            RememberBookmarkIcon(host, host.Url, bytes);
            // Иконка сайта — для записей истории (страниц, на которые нет закладок).
            if (IsWebUrl(host.Url)) SaveBookmarkIcon(HostIconKey(HostOf(host.Url)), bytes);
            if (image.PixelWidth < 48) _ = SharperBookmarkIconAsync(host, cw, bytes);
            if (host is PinnedSite site) _files?.Write(Store.IconFile(site.Id), bytes);
        }
        catch (Exception ex) { App.Log(ex); /* иконка необязательна */ }
    }

    /// <summary>Ищет настоящий логотип у самого сайта, пока у приложения только крохотный favicon.</summary>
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
            if (result == null || result.Width <= site.IconWidth || !AllSites.Contains(site)) return;

            site.Icon = IconService.Decode(result.Png);
            site.IconWidth = result.Width;
            _files?.Write(Store.IconFile(site.Id), result.Png);
        }
        catch (Exception ex) { App.Log(ex); /* логотип не нашёлся — останется то, что есть */ }
    }

    private async void OnNewWindow(PageHost source, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Ссылки target=_blank и window.open открываем во вкладке; профиль общий, поэтому вход через
        // всплывающее окно (OAuth) доходит до страницы-родителя.
        // Ссылка из приложения — во внешний браузер, если так выбрано в настройках для панели, с которой оно открыто.
        if (source is PinnedSite app && OpensExternally(app, e))
        {
            e.Handled = true;
            // Попап закрываем, чтобы он не заслонял внешний браузер (отдельное окно приложения остаётся).
            _edge?.CloseAll();
            OpenExternally(e.Uri);
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            // Ссылка из приложения: показываем браузер, а попап приложения убираем, чтобы он не закрывал вкладку.
            if (source is PinnedSite && e.IsUserInitiated)
            {
                _edge?.CloseAll();
                if (!IsVisible || _inTray || WindowState == WindowState.Minimized) ShowFromTray(null);
            }

            // Средний щелчок или Ctrl+щелчок по ссылке во вкладке — новая вкладка в фоне, открытая остаётся на месте.
            var background = source is BrowserTab && _backgroundOpenHost == source && DateTime.UtcNow < _backgroundOpenUntil;
            if (background) _backgroundOpenHost = null;
            BrowserTab tab;
            if (background)
            {
                var after = _backgroundFrom == _active && IsOpenOrInserting(_backgroundTail)
                    ? _backgroundTail
                    : _active as BrowserTab;
                // Страницу движка сейчас не создаём (иначе открытая страница мигает): вкладка загрузит адрес,
                // когда её откроют. Ссылка в фоне — обычный переход по адресу, связь с открывшей страницей ей не нужна.
                tab = CreatePendingTab(e.Uri, null, after);
                _backgroundTail = tab;
                _backgroundFrom = _active;
                e.Handled = true;
                return;
            }
            else
            {
                tab = CreateTab(insertAfter: _active as BrowserTab);
                if (e.IsUserInitiated) Activate(tab);
            }

            var options = _env!.CreateCoreWebView2ControllerOptions();
            options.ProfileName = tab.ProfileName;
            await tab.View.EnsureCoreWebView2Async(_env, options);
            await WireAsync(tab);
            e.NewWindow = tab.View.CoreWebView2;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            e.Handled = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>Контекстное меню страницы: при выделенном тексте сверху пункт «Искать «…» в Google/Яндексе».</summary>
    private void OnPageContextMenu(PageHost host, CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        // Пункты расширений (chrome.contextMenus) — для вкладок и приложений.
        try { ExtensionMenus.AddPageItems(cw, e, host.EngineWindow > 0 ? host.EngineWindow : null); }
        catch (Exception ex) { App.Log(ex); }
        try { AddOpenImageItem(host, cw, e); }
        catch (Exception ex) { App.Log(ex); }
        try
        {
            var target = e.ContextMenuTarget;
            if (!target.HasSelection) return;
            var text = System.Text.RegularExpressions.Regex.Replace(target.SelectionText ?? "", @"\s+", " ").Trim();
            if (text.Length == 0) return;
            var shown = text.Length > 32 ? text[..32].TrimEnd() + "…" : text;
            var engine = _ui.SearchEngine == SearchEngine.Yandex ? "Яндексе" : "Google";
            var item = cw.Environment.CreateContextMenuItem($"Искать «{shown.Replace("&", "&&")}» в {engine}", null,
                CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                OpenUrlInNewTab(UrlUtil.SearchUrl(_ui.SearchEngine, text));
                if (host is not BrowserTab) ShowThisWindow(); // искали из приложения (попап, окно) — показываем браузер
            });
            var separator = cw.Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator);
            e.MenuItems.Insert(0, separator);
            e.MenuItems.Insert(0, item);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>
    /// Картинка на странице: «Открыть картинку в новой вкладке» — рядом с «Копировать ссылку на изображение».
    /// Из вкладки картинка открывается в фоне (как в Chrome), из приложения — в браузере, сразу.
    /// </summary>
    private void AddOpenImageItem(PageHost host, CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        var target = e.ContextMenuTarget;
        if (target.Kind != CoreWebView2ContextMenuTargetKind.Image || !target.HasSourceUri) return;
        var src = target.SourceUri;
        // data: и blob: движок не даёт открыть отдельной страницей — пункт был бы пустым.
        if (!Uri.TryCreate(src, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
        var item = cw.Environment.CreateContextMenuItem("Открыть картинку в новой вкладке", null, CoreWebView2ContextMenuItemKind.Command);
        item.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (host is BrowserTab && WindowOf(host) is { } w) w.OpenUrlInBackground(src);
            else
            {
                OpenUrlInNewTab(src);
                ShowThisWindow();
            }
        });
        var items = e.MenuItems;
        var at = 0;
        for (var i = 0; i < items.Count; i++)
            if (items[i].Name is "saveImageAs" or "copyImage" or "copyImageLocation") { at = i; break; }
        items.Insert(at, item);
    }

    /// <summary>Адрес — в новой фоновой вкладке рядом с открытой (следующие — за ней по порядку), как средним щелчком по ссылке.</summary>
    private void OpenUrlInBackground(string url)
    {
        var after = _backgroundFrom == _active && IsOpenOrInserting(_backgroundTail)
            ? _backgroundTail
            : _active as BrowserTab;
        var tab = CreatePendingTab(url, null, after);
        _backgroundTail = tab;
        _backgroundFrom = _active;
    }

    // ───────────────────────────── вкладки ─────────────────────────────

    private BrowserTab CreateTab(bool isNew = false, BrowserTab? insertAfter = null)
    {
        var tab = new BrowserTab { ProfileName = MainProfile, IsNewTab = isNew };
        Attach(tab);

        var index = insertAfter != null ? _tabs.IndexOf(insertAfter) : -1;
        if (index >= 0) _tabs.Insert(index + 1, tab);
        else _tabs.Add(tab);
        return tab;
    }

    /// <summary>
    /// Фоновая вкладка без страницы (см. <see cref="BrowserTab.PendingUrl"/>): название — из закладки или адрес,
    /// иконка — запомненная для этого адреса; страница загрузится, когда вкладку откроют (Activate).
    /// </summary>
    /// <summary>Фоновые вкладки, которые ещё ждут снимка открытой страницы и пока не стоят в полосе вкладок.</summary>
    private readonly HashSet<BrowserTab> _insertingTabs = new();
    private Task _tabInserts = Task.CompletedTask;

    /// <summary>Вкладка открыта или вот-вот встанет в полосу (ждёт снимка страницы).</summary>
    private bool IsOpenOrInserting(BrowserTab? tab) => tab != null && (_tabs.Contains(tab) || _insertingTabs.Contains(tab));

    /// <summary>
    /// Вкладка встаёт в полосу, только когда под открытой страницей уже нарисован её снимок: перерисовка окна при
    /// новой вкладке изредка оставляла на кадр на месте страницы дыру насквозь, теперь в такой кадр видна та же
    /// страница. Снимок убирается вскоре после того, как вкладка встала. Вкладки ставятся строго по очереди.
    /// </summary>
    private async Task InsertPendingTabAsync(Task before, BrowserTab tab, BrowserTab? insertAfter)
    {
        try { await before; } catch { }
        var view = _active?.View as PageView;
        var frozen = view != null && await view.FreezeAsync();
        _insertingTabs.Remove(tab);
        var index = insertAfter != null ? _tabs.IndexOf(insertAfter) : -1;
        if (index >= 0) _tabs.Insert(index + 1, tab);
        else _tabs.Add(tab);
        // Страница вкладки создаётся сразу, пока снимок открытой страницы ещё лежит под ней (создание страницы движка
        // заставляет открытую мигнуть), и грузится в фоне — к открытию вкладки она уже готова.
        if (tab.PendingUrl is { } url)
        {
            try { await PreloadTabAsync(tab, url); }
            catch (Exception ex) { App.Log(ex); }
        }
        if (frozen) view!.UnfreezeLater(700);
    }

    /// <summary>
    /// Фоновая вкладка: страница создаётся в скрытом окне (TabParking) и грузит адрес сразу, но без звука, а видео
    /// и аудио не запускаются, пока вкладку не откроют (HoldMediaScript). Открыли — всё играет как обычно (ReleaseHold).
    /// </summary>
    private async Task PreloadTabAsync(BrowserTab tab, string url)
    {
        if (tab.PendingUrl != url || WindowOf(tab) is not { } w) return; // уже открыли (страница создана в Activate) или закрыли
        tab.PendingUrl = null;
        tab.Parked = true;
        tab.View.Visibility = Visibility.Collapsed;
        tab.View.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 0x16, 0x16, 0x16);
        TabParking.Park(tab.View, new Size(w.ContentHost.ActualWidth, w.ContentHost.ActualHeight));
        await InitAsync(tab, null);
        CoreWebView2? cw = null;
        try { cw = tab.View.CoreWebView2; } catch { /* вкладку закрыли, пока создавалась страница */ }
        if (cw == null) return;
        if (tab.Parked)
        {
            tab.Held = true;
            tab.MuteAfterHold = false;
            cw.IsMuted = true;
            try
            {
                var id = await cw.AddScriptToExecuteOnDocumentCreatedAsync(HoldMediaScript);
                // Пока скрипт добавлялся, вкладку уже открыли — новым страницам он не нужен.
                if (tab.Held) tab.HoldScriptId = id;
                else cw.RemoveScriptToExecuteOnDocumentCreated(id);
            }
            catch { /* страницу закрыли */ }
        }
        try { cw.Navigate(url); } catch { /* закрыли */ }
    }

    /// <summary>
    /// Пока фоновую вкладку не показывали (страница скрыта), её видео и аудио не запускаются: play() ждёт, а то, что
    /// запустилось само (autoplay), ставится на паузу. При первом показе всё отложенное запускается.
    /// </summary>
    private const string HoldMediaScript = """
        (function () {
          if (document.visibilityState !== 'hidden') return;
          var P = HTMLMediaElement.prototype, play = P.play, held = true, waiting = [];
          P.play = function () {
            if (!held) return play.apply(this, arguments);
            var el = this;
            return new Promise(function (res, rej) { waiting.push([el, res, rej]); });
          };
          function stop(e) {
            var el = e.target;
            if (!held || !(el instanceof HTMLMediaElement)) return;
            el.pause();
            waiting.push([el, null, null]);
          }
          window.addEventListener('play', stop, true);
          document.addEventListener('visibilitychange', function on() {
            if (document.visibilityState !== 'visible') return;
            document.removeEventListener('visibilitychange', on);
            window.removeEventListener('play', stop, true);
            held = false;
            var list = waiting, seen = [];
            waiting = [];
            list.forEach(function (w) {
              var p = seen.indexOf(w[0]) >= 0 && !w[0].paused ? Promise.resolve() : play.call(w[0]);
              seen.push(w[0]);
              if (w[1]) p.then(w[1], w[2]); else p.catch(function () {});
            });
          });
        })();
        """;

    /// <summary>Фоновую вкладку открыли впервые: звук — как выбран для неё, скрипт придержки новым страницам не нужен.</summary>
    private static void ReleaseHold(BrowserTab tab)
    {
        if (!tab.Held) return;
        tab.Held = false;
        CoreWebView2? cw = null;
        try { cw = tab.View.CoreWebView2; } catch { }
        if (cw == null) return;
        if (tab.HoldScriptId is { } id)
        {
            try { cw.RemoveScriptToExecuteOnDocumentCreated(id); } catch { }
            tab.HoldScriptId = null;
        }
        cw.IsMuted = tab.MuteAfterHold || tab.MutedBySite;
        tab.IsMuted = cw.IsMuted;
    }

    private BrowserTab CreatePendingTab(string url, string? title, BrowserTab? insertAfter)
    {
        // Даже пустое окно под будущую страницу (WebView2 — окно Windows) в окно браузера пока не кладём: его
        // появление рядом с открытой страницей тоже заставляло её мигнуть. Его добавит Activate при первом показе.
        var tab = new BrowserTab { ProfileName = MainProfile };
        _insertingTabs.Add(tab);
        _tabInserts = InsertPendingTabAsync(_tabInserts, tab, insertAfter);
        tab.Url = url;
        if (!string.IsNullOrWhiteSpace(title)) tab.Title = title;
        if (IsWebUrl(url)) tab.Icon = IconFor(IconKey(url)) ?? IconFor(IconKey(new Uri(url).GetLeftPart(UriPartial.Authority))) ?? IconFor(HostIconKey(HostOf(url)));
        tab.PendingUrl = url;
        return tab;
    }

    /// <summary>«+» и Ctrl+T: стартовая вкладка (в режиме «одна» — та самая единственная, иначе новая).</summary>
    private async Task OpenStartAsync()
    {
        if (_ui.StartMode == StartTabMode.Single) ShowHome();
        else await OpenStartTabAsync();
    }

    /// <summary>Режим «одна»: показывает стартовую страницу, создав её при первом обращении.</summary>
    private void ShowHome()
    {
        if (_home == null)
        {
            _home = new BrowserTab { ProfileName = MainProfile, IsNewTab = true };
            _homeReady = false;
            Attach(_home);
            _ = InitAsync(_home, StartUrl);
        }
        // Фокус — в строку адреса: сразу печатать или вставлять адрес.
        Activate(_home, focusView: false);
        FocusAddressForNewTab(_home);
    }

    /// <summary>Режим «сколько угодно»: новая стартовая вкладка, как в Chrome.</summary>
    private async Task OpenStartTabAsync()
    {
        var tab = CreateTab(isNew: true);
        Activate(tab, focusView: false);
        FocusAddressForNewTab(tab);
        await InitAsync(tab, StartUrl);
        // Пока грузилась страница, фокус мог уйти в её окно — вернуть, если вкладка всё ещё открыта.
        FocusAddressForNewTab(tab);
    }

    /// <summary>Новая вкладка: курсор в строке адреса — сразу печатать или вставлять адрес.</summary>
    private void FocusAddressForNewTab(BrowserTab tab)
    {
        if (_active != tab || AddressBox.IsKeyboardFocusWithin) return;
        AddressBox.Focus();
        Keyboard.Focus(AddressBox);
        // Окно страницы (WebView2) может забрать фокус уже после показа — повторить, когда интерфейс устоится.
        Dispatcher.BeginInvoke(() =>
        {
            if (_active == tab && !AddressBox.IsKeyboardFocusWithin) { AddressBox.Focus(); Keyboard.Focus(AddressBox); }
        }, DispatcherPriority.Input);
    }

    private string StartUrl => UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl;

    private void OpenUrlInNewTab(string url)
    {
        if (UrlUtil.IsSettings(url)) { OpenSettings(url); return; }
        var tab = CreateTab(insertAfter: _active as BrowserTab);
        Activate(tab);
        _openedFromBookmark.AddOrUpdate(tab, url);
        _ = InitAsync(tab, url);
    }

    /// <summary>Закрытая вкладка выгружается из памяти.</summary>
    /// <summary>Вкладки в порядке, в котором их открывали (последняя — открытая сейчас).</summary>
    private readonly List<BrowserTab> _tabHistory = new();

    private void CloseTab(BrowserTab tab)
    {
        RememberClosedTab(tab); // для Ctrl+Shift+T
        RemoveTab(tab, dispose: true);
    }

    /// <summary>Убирает вкладку из окна: закрывает её (dispose) или отдаёт другому окну (страница остаётся жива).</summary>
    /// <param name="keepWindow">Не закрывать дополнительное окно, даже если из него унесли последнюю вкладку (останется стартовая).</param>
    private void RemoveTab(BrowserTab tab, bool dispose, bool keepWindow = false)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;

        var wasActive = _active == tab;
        _tabs.RemoveAt(index);
        _tabHistory.Remove(tab);
        if (wasActive) _active = null;
        if (dispose) Detach(tab);
        else ContentHost.Children.Remove(tab.View);
        ExtensionsHub.Runtime?.StateChanged();

        // Из дополнительного окна унесли последнюю вкладку — окно больше не нужно.
        if (!dispose && !keepWindow && !_isPrimary && _tabs.Count == 0 && _home == null) { Close(); return; }
        if (!wasActive) return;
        if (_tabs.Count == 0) { _ = OpenStartAsync(); return; } // последнюю вкладку закрыть нельзя: показывается стартовая
        switch (_ui.TabCloseTarget)
        {
            case TabCloseTarget.NewTab:
                _ = OpenStartAsync();
                break;
            case TabCloseTarget.Rightmost:
                Activate(_tabs[^1]);
                break;
            default:
                // Предыдущая открытая вкладка (по истории переключений), а если её нет — соседняя.
                var previous = _tabHistory.LastOrDefault(t => _tabs.Contains(t));
                Activate(previous ?? _tabs[Math.Min(index, _tabs.Count - 1)]);
                break;
        }
    }

    /// <summary>Сменился режим стартовой вкладки или её адрес.</summary>
    private void ApplyStartMode(UiSettings old)
    {
        if (_env == null) return;
        if (old.StartMode != _ui.StartMode)
        {
            if (_ui.StartMode == StartTabMode.Multiple && _home != null)
            {
                // Единственная стартовая становится обычной стартовой вкладкой.
                var home = _home;
                _home = null;
                if (_active == home) { _tabs.Add(home); Activate(home, focusView: false); }
                else Detach(home);
            }
            else if (_ui.StartMode == StartTabMode.Single)
            {
                var starts = _tabs.Where(t => t.IsNewTab).ToList();
                var showHome = starts.Contains(_active as BrowserTab ?? new BrowserTab()) || _tabs.Count == starts.Count;
                foreach (var t in starts)
                {
                    _tabs.Remove(t);
                    if (_active == t) _active = null;
                    Detach(t);
                }
                if (showHome || _active == null) ShowHome();
            }
        }
        else if (old.StartUrl != _ui.StartUrl && _home?.View.CoreWebView2 is { } cw)
        {
            _homeReady = false;
            cw.Navigate(StartUrl);
        }
        UpdateTabStrip();
    }

    /// <summary>
    /// Полоса вкладок: стартовая вкладка как вкладка не рисуется. Нет ни одной обычной вкладки — вкладок не видно совсем;
    /// есть — справа от них «+».
    /// </summary>
    private void UpdateTabStrip()
    {
        var visible = _ui.StartMode == StartTabMode.Single
            ? _tabs.Count > 0
            : _tabs.Any(t => !t.IsNewTab) || _tabs.Count > 1;
        TabStrip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        UpdateTabDividers();
        UpdateTabWidth();
        UpdateTopLayout();
    }

    private void UpdateTabDividers()
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            _tabs[i].ShowDivider = i > 0 && !_tabs[i].IsActive && !_tabs[i - 1].IsActive;
            _tabs[i].ShowEndDivider = i == _tabs.Count - 1 && !_tabs[i].IsActive;
        }
    }

    /// <summary>Вкладки сжимаются, чтобы не залезать на кнопки окна и оставлять место, за которое окно перетаскивают.</summary>
    private void UpdateTabWidth()
    {
        var count = Math.Max(1, _tabs.Count);
        var room = TabArea.ActualWidth - 2 - NewTabButton.ActualWidth - 4 - 56;
        if (room <= 0) return;
        var width = Math.Clamp(Math.Floor(room / count) - 2, 44, 220);
        // Та же ширина — ресурс не трогаем: его замена перекладывает все вкладки.
        if (Math.Abs(TabWidth - width) < 0.5) return;
        TabsList.Resources["TabWidth"] = width;
    }

    /// <summary>
    /// Ширина вкладки. Хранится в ресурсах полосы вкладок, а не окна: смена ресурса окна заставляет WPF перерисовать
    /// всё окно, в том числе прозрачное место под страницей, — и страница на кадр пропадала (чёрное и «дыра» насквозь).
    /// </summary>
    private double TabWidth => TabsList.Resources["TabWidth"] is double w && w > 0 ? w : 200;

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
        // Фоновая вкладка, которую открывают впервые: её страница ещё нигде не лежит (см. CreatePendingTab)
        // или уже загрузилась в скрытом окне (PreloadTabAsync) — переезжает сюда.
        if (host is BrowserTab { PendingUrl: not null } fresh && fresh.View.Parent == null) Attach(fresh);
        if (host is BrowserTab { Parked: true } parked)
        {
            parked.Parked = false;
            if (parked.View.Parent != ContentHost) Attach(parked);
        }
        if (host is BrowserTab opened && opened != _home)
        {
            _tabHistory.Remove(opened);
            _tabHistory.Add(opened);
        }
        if (host is PinnedSite site)
        {
            EnsureLoaded(site);
            // Страница могла остаться в попапе или окне приложения: забираем её обратно в браузер.
            if (!ContentHost.Children.Contains(site.View))
            {
                _edge?.Release(site);
                foreach (var w in AllWindows.Where(w => w != this))
                {
                    w.ContentHost.Children.Remove(site.View);
                    if (w._active == site) { w._active = null; w.ShowFallback(); }
                }
                (site.View.Parent as Panel)?.Children.Remove(site.View);
                ContentHost.Children.Add(site.View);
            }
        }
        _active = host;
        var settings = host is BrowserTab { IsSettings: true };
        ShowSettingsView(settings);
        // Приложение «открыто», если оно открыто в этом окне или в любом другом окне браузера: окно, где переключились
        // на вкладку, снимает выделение только со своего приложения, а не с открытого в соседнем окне.
        foreach (var s in AllSites) s.IsActive = s == host || AllWindows.Any(w => w != this && w._active == s);
        foreach (var t in _tabs) t.IsActive = t == host;
        UpdateTabDividers();
        // Фоновая вкладка, чья страница создаётся только сейчас: её окно показываем, когда движок её подготовит
        // (OpenLazyAsync). Пока на месте страницы — пустой фон со скруглённым углом. Показанная сразу, свежая
        // страница первые кадры рисовалась без скругления — угол на глазах «появлялся».
        var revealLater = host is BrowserTab { PendingUrl: not null };
        // Форма страницы — до её показа, а не после: иначе при переключении видно, как появляется скруглённый угол.
        if (host != null && ContentHost.Children.Contains(host.View)) ApplyContentCorner(host.View);
        foreach (var view in ContentHost.Children.OfType<WebView2>())
            view.Visibility = host != null && view == host.View && !revealLater ? Visibility.Visible : Visibility.Collapsed;

        UpdateAddress(true);
        UpdateNav();
        UpdateWindowTitle();
        QueueTint();
        UpdateTintTimer();
        if (host != null)
        {
            var view = host.View;
            Dispatcher.BeginInvoke(() => { if (ContentHost.Children.Contains(view)) ApplyContentCorner(view); }, DispatcherPriority.Loaded);
        }
        if (settings) SettingsPage.Focus();
        else if (host != null && focusView) host.View.Focus();
        // Страница уже видна (visibilitychange запустит отложенные видео) — включаем звук.
        if (host is BrowserTab { Held: true } held) ReleaseHold(held);
        ExtActivated();
        // Вкладку открыли в фоне — её страница создаётся только сейчас.
        if (host is BrowserTab { PendingUrl: { } pending } lazy)
        {
            lazy.PendingUrl = null;
            _ = OpenLazyAsync(lazy, pending, focusView && !settings);
        }
    }

    /// <summary>
    /// Создать страницу фоновой вкладки, которую открыли впервые, и показать её, когда движок начнёт её рисовать
    /// (или через полторы секунды, если медлит) — и только если вкладка всё ещё открыта.
    /// </summary>
    private async Task OpenLazyAsync(BrowserTab tab, string url, bool focus)
    {
        await InitAsync(tab, url);
        CoreWebView2? cw = null;
        try { cw = tab.View.CoreWebView2; } catch { }
        if (cw != null)
        {
            var ready = new TaskCompletionSource();
            void OnLoading(object? s, CoreWebView2ContentLoadingEventArgs e) => ready.TrySetResult();
            void OnCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e) => ready.TrySetResult();
            cw.ContentLoading += OnLoading;
            cw.NavigationCompleted += OnCompleted;
            await Task.WhenAny(ready.Task, Task.Delay(1500));
            try { cw.ContentLoading -= OnLoading; cw.NavigationCompleted -= OnCompleted; } catch { }
        }
        var w = WindowOf(tab) ?? this;
        if (w._active != tab || tab.View.Visibility == Visibility.Visible || !w.ContentHost.Children.Contains(tab.View)) return;
        w.ApplyContentCorner(tab.View);
        tab.View.Visibility = Visibility.Visible;
        if (focus) tab.View.Focus();
    }

    /// <summary>Открытую страницу забрали (в попап): показываем вкладку или стартовую.</summary>
    private void ShowFallback()
    {
        if (_tabs.LastOrDefault() is { } tab) Activate(tab, focusView: false);
        else _ = OpenStartAsync();
    }

    // ───────────────────────────── адресная строка и навигация ─────────────────────────────

    private void UpdateAddress(bool force = false)
    {
        UpdateStar();
        UpdateBookmarksBar();
        UpdateSearchButtonsVisibility();
        _addressFull = _active is null or BrowserTab { IsNewTab: true } ? "" : _active.Url ?? "";
        _addressShort = ShortAddress(_addressFull);
        if (!force && AddressBox.IsKeyboardFocusWithin) { UpdateAddressTitle(); return; }
        _suggestSetting = true;
        try { AddressBox.Text = AddressBox.IsKeyboardFocusWithin ? _addressFull : _addressShort; }
        finally { _suggestSetting = false; }
        UpdateAddressTitle();
    }

    /// <summary>Полный адрес открытой страницы и то, что видно в строке без фокуса (только сайт).</summary>
    private string _addressFull = "", _addressShort = "";

    /// <summary>Без фокуса строка адреса показывает только сайт, как Яндекс: «youtube.com» вместо полного адреса.</summary>
    private static string ShortAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0) return url;
        var host = u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
        return u.IsDefaultPort ? host : host + ":" + u.Port;
    }

    /// <summary>Заголовок страницы по центру строки адреса — пока курсор не в ней. Не налезает на адрес слева.</summary>
    private void UpdateAddressTitle()
    {
        var host = _active;
        var title = host != null && host != _home && host is not BrowserTab { IsNewTab: true } ? host.Title?.Trim() : null;
        if (string.IsNullOrEmpty(title) || AddressBox.IsKeyboardFocusWithin || AddressBox.Text != _addressShort
            || string.Equals(title, _addressShort, StringComparison.OrdinalIgnoreCase))
        {
            AddressTitle.Visibility = Visibility.Collapsed;
            return;
        }
        AddressTitle.Text = title;
        // Отступ с обеих сторон — шире адреса слева: надпись остаётся по центру и не заходит на адрес.
        var width = new FormattedText(AddressBox.Text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(AddressBox.FontFamily, AddressBox.FontStyle, AddressBox.FontWeight, AddressBox.FontStretch),
            AddressBox.FontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip).WidthIncludingTrailingWhitespace;
        var side = Math.Ceiling(width) + 24;
        AddressTitle.Margin = new Thickness(side, 0, side, 0);
        AddressTitle.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Заголовок окна (его видно на панели задач и в Alt+Tab) — заголовок открытой страницы; на новой вкладке и
    /// стартовой — просто название браузера.
    /// </summary>
    private void UpdateWindowTitle()
    {
        var host = _active;
        string? title = null;
        if (host != null && host != _home && host is not BrowserTab { IsNewTab: true })
            title = !string.IsNullOrWhiteSpace(host.Title) ? host.Title : host.DisplayTitle;
        title = string.IsNullOrWhiteSpace(title) ? AppName : title.Trim();
        if (Title != title) Title = title;
        UpdateAddressTitle();
    }

    private const string AppName = "MyBrowser";

    private void UpdateNav()
    {
        var cw = _active?.View.CoreWebView2;
        BackButton.IsEnabled = cw?.CanGoBack ?? false;
        ForwardButton.IsEnabled = cw?.CanGoForward ?? false;
        var loading = _active?.IsLoading ?? false;
        ReloadButton.Content = loading ? "" : "";
        ReloadButton.ToolTip = loading ? "Остановить" : "Обновить";
        UpdateAutoReloadLabel();
    }

    private void NavigateFromAddress()
    {
        HideSuggestions();
        var text = AddressBox.Text.Trim();
        if (text.Length == 0) return;
        OpenFromAddress(UrlUtil.NormalizeAddress(text, _ui.SearchEngine));
    }

    /// <summary>Открывает адрес из строки адреса: в открытой вкладке, а на стартовой или в приложении — в новой.</summary>
    private void OpenFromAddress(string url, bool newTab = false)
    {
        if (UrlUtil.IsSettings(url)) { OpenSettings(url); return; }

        if (!newTab && _active is BrowserTab tab && tab != _home && tab.View.CoreWebView2 != null)
        {
            tab.View.CoreWebView2.Navigate(url);
            _openedFromBookmark.AddOrUpdate(tab, url);
            tab.View.Focus();
        }
        else
        {
            OpenUrlInNewTab(url); // стартовая («одна») или приложение: адрес открываем в новой вкладке
        }
    }

    private bool _addressNoSelect;

    /// <summary>Курсор в строку адреса. На новой вкладке — без выделения текста, Ctrl+L — с выделением.</summary>
    private void FocusAddress(bool select = true)
    {
        _addressNoSelect = !select;
        AddressBox.Focus();
        Keyboard.Focus(AddressBox);
        if (select) AddressBox.SelectAll();
        else AddressBox.CaretIndex = AddressBox.Text.Length;
        _addressNoSelect = false;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _active?.View.CoreWebView2?.GoBack();
    private void Forward_Click(object sender, RoutedEventArgs e) => _active?.View.CoreWebView2?.GoForward();

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        var cw = _active?.View.CoreWebView2;
        if (cw == null) return;
        if (_active!.IsLoading) { cw.Stop(); return; }
        // Стартовую страницу браузер отдаёт из кэша, и обычное обновление её не меняет — обновляем мимо кэша, как Ctrl+F5.
        if (_active is BrowserTab { IsNewTab: true })
        {
            _active.IsLoading = true;
            UpdateNav();
            _ = cw.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}");
        }
        else cw.Reload();
    }

    // ───────────────────────────── приложения ─────────────────────────────

    private PinnedSite AddSiteInternal(SiteConfig sc)
    {
        var site = new PinnedSite
        {
            Id = sc.Id,
            Name = sc.Name,
            StartUrl = sc.Url,
            Url = sc.Url,
            IconOverride = sc.IconUrl,
            ProfileName = MainProfile, // профиль общий: вошли один раз — вход работает везде
            Preload = sc.Preload,
            KeepAlive = sc.KeepAlive,
            Popup = sc.Popup,
            SidebarPopup = sc.SidebarPopup,
            Window = sc.Window,
            IsExtra = sc.Extra,
        };

        if (_files?.Read(Store.IconFile(sc.Id)) is { } iconBytes)
        {
            try
            {
                var image = IconService.Decode(iconBytes);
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

        site.PropertyChanged += OnSitePropertyChanged;
        if (site.IsExtra) _extra.Items.Add(site); else _sites.Add(site);
        if (site.Preload) EnsureLoaded(site);
        return site;
    }

    private void OnSitePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PinnedSite.IsAlive)) UpdateMoreCell();
    }

    /// <summary>Создаёт страницу приложения, если она ещё не загружена (или была выгружена из памяти).</summary>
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
        UnregisterExtHost(site); // как в Detach: мост расширений не должен держать закрытую страницу
        MediaControls.Detach(site);
        var old = site.ResetView();
        (old.Parent as Panel)?.Children.Remove(old);
        old.Dispose();
        site.TitleBadge = 0;
        site.ScriptBadge = -1;
        site.UpdateBadge();
        UpdateTrayBadge();
    }

    private ObservableCollection<PinnedSite> ListOf(PinnedSite site) => site.IsExtra ? _extra.Items : _sites;

    public void AddApp(bool extra)
    {
        var dialog = new AddSiteWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultUrl == null) return;

        var sc = new SiteConfig
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = dialog.ResultUrl,
            Name = dialog.ResultName ?? UrlUtil.HostOf(dialog.ResultUrl),
            IconUrl = dialog.ResultIconUrl,
            Extra = extra,
        };

        if (dialog.ResultIconPng != null)
        {
            _files?.Write(Store.IconFile(sc.Id), dialog.ResultIconPng);
        }

        AddSiteInternal(sc);
        SaveConfig();
    }

    public void RemoveApp(PinnedSite site)
    {
        if (_active == site) { _active = null; ShowFallback(); }
        // Профиль общий для всего браузера — его не трогаем, удаляется только само приложение.
        ListOf(site).Remove(site);
        site.PropertyChanged -= OnSitePropertyChanged;
        UpdateTrayBadge();
        if (site.IsAlive) Detach(site);
        else _edge?.Release(site);
        _files?.Delete(Store.IconFile(site.Id));
        SaveConfig();
    }

    public void MoveApp(PinnedSite site, int delta)
    {
        var list = ListOf(site);
        var i = list.IndexOf(site);
        var j = Math.Clamp(i + delta, 0, list.Count - 1);
        if (i < 0 || i == j) return;
        list.Move(i, j);
        SaveConfig();
    }

    public void SetExtra(PinnedSite site, bool extra)
    {
        if (site.IsExtra == extra) return;
        ListOf(site).Remove(site);
        site.IsExtra = extra;
        ListOf(site).Add(site);
        SaveConfig();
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

    private void SiteExtra_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite site) SetExtra(site, !site.IsExtra);
    }

    /// <summary>Меню приложения на всплывающей панели — те же пункты, что у иконки на боковой.</summary>
    private void FillSiteMenu(ContextMenu menu, PinnedSite site)
    {
        MenuItem Item(string header, RoutedEventHandler click, bool check = false, bool isChecked = false)
        {
            var mi = new MenuItem { Header = header, DataContext = site, IsCheckable = check, IsChecked = isChecked };
            mi.Click += click;
            menu.Items.Add(mi);
            return mi;
        }
        Item("Обновить", SiteReload_Click).IsEnabled = site.IsAlive;
        if (site.IsAlive)
            Item("Выгрузить из памяти", SiteUnload_Click).ToolTip =
                "Страница приложения закроется и освободит память; при следующем открытии загрузится заново";
        else Item("Загрузить в память", SiteLoad_Click).ToolTip = "Приложение загрузится в фоне и будет готово, когда его откроют";
        menu.Items.Add(new Separator());
        Item("Загружать в память сразу", (s, e) => { site.Preload = !site.Preload; SitePreload_Click(s, e); }, true, site.Preload)
            .ToolTip = "Приложение загружается в фоне сразу при запуске браузера";
        Item("Держать в памяти постоянно", (s, e) => { site.KeepAlive = !site.KeepAlive; SiteKeepAlive_Click(s, e); }, true, site.KeepAlive)
            .ToolTip = "Не выгружать приложение, когда закрывается его попап";
        Item("Дополнительное (за «⋯»)", SiteExtra_Click, true, site.IsExtra);
        menu.Items.Add(new Separator());
        Item("Удалить с панелей", SiteRemove_Click);
    }

    /// <summary>
    /// Меню иконки на боковой панели строится только при открытии: раньше у каждой иконки было своё готовое меню
    /// с привязками, и оно создавалось и держалось в памяти для каждого приложения в каждом окне.
    /// </summary>
    private void Site_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not PinnedSite site) return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = fe, Placement = PlacementMode.MousePoint };
        FillSiteMenu(menu, site);
        menu.IsOpen = true;
    }

    private void SiteLoad_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite site) EnsureLoaded(site);
    }

    private void SiteUnload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PinnedSite site) return;
        // Открытое в окне браузера приложение сначала уступает место стартовой вкладке.
        foreach (var w in AllWindows)
            if (w._active == site) { w._active = null; site.IsActive = false; w.ShowFallback(); }
        Unload(site);
    }

    private void SiteReload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite site) site.View.CoreWebView2?.Reload();
    }

    private void SiteRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PinnedSite site) RemoveApp(site);
    }

    private void UpdateMoreCell()
    {
        MoreCell.Visibility = _extra.HasAny ? Visibility.Visible : Visibility.Collapsed;
        MoreLoadedBar.Visibility = _extra.AnyAlive && _ui.LoadedStyle == LoadedStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
        if (!_extra.HasAny) _sidebarFlyout.Close();
    }

    // ───────────────────────────── боковая панель: щелчок и перетаскивание ─────────────────────────────

    // Щелчок по приложению открывает его попап. Если приложение удерживать секунду, его можно перетащить на другое место.
    private readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PinnedSite? _pressSite;
    private ItemsControl? _pressList;
    private Point _pressPoint;
    private bool _pressCancelled;
    private bool _dragging;

    private void Site_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PinnedSite site) return;
        _pressSite = site;
        _pressList = site.IsExtra ? ExtraList : SitesList;
        _pressPoint = e.GetPosition(this);
        _pressCancelled = false;
        _dragging = false;
        _holdTimer.Stop();
        _holdTimer.Start();
        Mouse.Capture(_pressList, CaptureMode.SubTree);
        e.Handled = true;
    }

    private void StartSidebarDrag()
    {
        _holdTimer.Stop();
        if (_pressSite == null || _pressCancelled) return;
        _dragging = true;
        _pressSite.IsDragging = true;
    }

    private void OnSidebarDragMove(object sender, MouseEventArgs e)
    {
        if (_pressSite == null) return;
        if (!_dragging)
        {
            // Сдвинули мышь, не дождавшись секунды, — это не щелчок и не перетаскивание.
            var d = e.GetPosition(this) - _pressPoint;
            if (Math.Abs(d.X) > 8 || Math.Abs(d.Y) > 8) { _pressCancelled = true; _holdTimer.Stop(); }
            return;
        }

        var list = _pressList!;
        var items = (ObservableCollection<PinnedSite>)list.ItemsSource;
        var from = items.IndexOf(_pressSite);
        if (from < 0) return;
        var y = e.GetPosition(list).Y;
        for (var i = 0; i < items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c) continue;
            var top = c.TranslatePoint(new Point(0, 0), list).Y;
            if (y < top || y >= top + c.ActualHeight) continue;
            if (i != from) items.Move(from, i);
            break;
        }
    }

    private void OnSidebarMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressSite == null) return;
        var site = _pressSite;
        var dragged = _dragging;
        var cancelled = _pressCancelled;
        _pressSite = null;
        _dragging = false;
        _holdTimer.Stop();
        site.IsDragging = false;
        Mouse.Capture(null);
        e.Handled = true;

        if (dragged) { RequestSave(); return; }
        if (cancelled) return;
        if (site.IsExtra) _sidebarFlyout.Close();
        _sidebarWindow = this;
        _edge?.OpenFromSidebar(site);
    }

    /// <summary>Где боковая панель на экране — от неё открывается попап приложения.</summary>
    private PopupAnchor? SidebarAnchor()
    {
        if (!_ui.ShowSidebar || !IsVisible || _inTray || WindowState == WindowState.Minimized || _fullscreen) return null;
        if (Native.ElementRect(Sidebar) is not { } r) return null;
        var m = Native.MonitorOf(Native.Handle(this));
        return m == null ? null : new PopupAnchor(PopupSource.Sidebar, m, r, EdgeSide.Left);
    }

    /// <summary>
    /// Файлы тащат над боковой панелью этого окна: иконка приложения под курсором (задержка — открыть его попап,
    /// чтобы положить файлы в страницу) или «⋯» (открыть список дополнительных).
    /// </summary>
    private EdgeController.DragTarget? SidebarDragTarget(Native.POINT p)
    {
        if (!_ui.ShowSidebar || !IsVisible || _inTray || WindowState == WindowState.Minimized || _fullscreen) return null;
        var inFlyout = _sidebarFlyout.Contains(p);
        // Окно браузера может быть закрыто другими окнами: считаем, только если под курсором именно оно (или его список «⋯»).
        if (!inFlyout && Native.RootWindowAt(p) != Native.Handle(this)) return null;

        var site = DragHit.SiteAt(SitesList, p) ?? (inFlyout ? DragHit.SiteAt(ExtraList, p) : null);
        if (site != null)
        {
            var brush = (Brush)FindResource("SidebarHoverBrush");
            return new EdgeController.DragTarget(site, () =>
            {
                if (_edge == null || (_edge.IsShowing(site) && _edge.SourceOf(site) == PopupSource.Sidebar)) return;
                _sidebarWindow = this;
                _edge.OpenFromSidebar(site);
            }, on =>
            {
                DragHit.Highlight(SitesList, on ? site : null, brush);
                DragHit.Highlight(ExtraList, on ? site : null, brush);
            });
        }
        if (_extra.HasAny && _sidebarFlyout.AnchorContains(p)) return new EdgeController.DragTarget(MoreCell, _sidebarFlyout.Open);
        return null;
    }

    private bool SidebarContains(Native.POINT p)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return false;
        if (Native.ElementRect(Sidebar) is { } r && r.Contains(p)) return true;
        return _sidebarFlyout.Contains(p);
    }

    // ───────────────────────────── трей, окно, настройки ─────────────────────────────

    private void Tray_Click(object sender, RoutedEventArgs e) => MinimizeToTray();
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Программу запустили второй раз — показываем уже открытое окно.</summary>
    public void BringToFront() => ShowFromTray(null);

    /// <summary>Штатный выход (команда «MyBrowser.exe --exit»): как пункт «Выход» в трее, страницы успевают сохранить данные.</summary>
    public async void ExitApp()
    {
        if (!_isPrimary) { _primaryWindow?.ExitApp(); return; }
        if (_exitStarted) return;
        _exitStarted = true;
        RememberPlace(save: false);
        FlushSettingsSave(); // изменения настроек, ещё ждущие отложенного сохранения
        SaveGlobal();
        try { await CloseForExitAsync(); }
        catch (Exception ex) { App.Log(ex); }
        _exiting = true;
        foreach (var w in AllWindows.Where(w => w != this).ToList()) w.Close();
        Close();
    }

    /// <summary>Выход начался (идёт сохранение и запечатывание профилей).</summary>
    private bool _exitStarted;

    /// <summary>Крестик окна (и Alt+F4): по настройке закрывает программу или сворачивает её в трей.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Дополнительное окно крестик просто закрывает (вместе с его вкладками).
        if (!_isPrimary) { base.OnClosing(e); return; }
        RememberPlace(save: true);
        // Открыты другие окна браузера: основное (оно держит приложения и трей) только прячется.
        var othersOpen = AllWindows.Any(w => w != this && w.IsVisible);
        if ((_ui.CloseToTray || othersOpen) && !_exiting && _env != null)
        {
            _closedAway = !_ui.CloseToTray;
            e.Cancel = true;
            if (_fullscreen && _active != null) OnFullScreen(_active, false);
            MinimizeToTray();
            return;
        }
        // Закрытие программы идёт через ExitApp: профиль с паролем должен успеть запечататься.
        if (!_exiting && _env != null)
        {
            e.Cancel = true;
            ExitApp();
            return;
        }
        base.OnClosing(e);
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) _lastState = WindowState;
        else _edge?.CloseSidebarPopup();
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        MaxButton.ToolTip = WindowState == WindowState.Maximized ? "Сделать оконным" : "Развернуть";
        // У оконного окна за правый и нижний края тянут: страница не должна закрывать эти полоски.
        ContentHost.Margin = WindowState == WindowState.Normal && !_fullscreen ? new Thickness(0, 0, 5, 5) : new Thickness(0);
    }

    private void MinimizeToTray()
    {
        if (_fullscreen) return;
        RememberPlace(save: true);
        _edge?.CloseSidebarPopup();
        _inTray = true;
        Hide();
    }

    /// <summary>Возвращает окно из трея; если передано приложение — открывает его в браузере.</summary>
    private void ShowFromTray(PinnedSite? site)
    {
        if (!_isPrimary) { _primaryWindow?.ShowFromTray(site); return; }
        _inTray = false;
        _closedAway = false;
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = _lastState;
        Activate();
        // Поднять поверх окон, даже если Windows не даёт перехватить фокус. Раньше — Topmost туда-обратно: окно со страницей мигало.
        Native.BringToFront(this);
        EnsureOnTargetMonitor();
        if (site != null) Activate(site);
        // Пока окно было в трее, страницу выгрузили или она осталась в попапе.
        else if (_active is PinnedSite ps && (!ps.IsAlive || !ContentHost.Children.Contains(ps.View))) Activate(ps);
    }

    /// <summary>Забирает страницу приложения из браузера в попап или окно (загружает, если она выгружена).</summary>
    private void TakeView(PinnedSite site)
    {
        EnsureLoaded(site);
        ApplyContentCorner(site.View, round: false); // в попапе и отдельном окне угол не скругляем
        foreach (var w in AllWindows)
        {
            w.ContentHost.Children.Remove(site.View);
            if (w._active == site) { w._active = null; site.IsActive = false; w.ShowFallback(); }
        }
        site.View.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Попап или окно приложения закрыли крестиком: если приложение не просили держать в памяти — выгружаем.
    /// Простое переключение между приложениями и щелчок мимо попапа страницу не выгружают.
    /// </summary>
    private void ClosedByCross(PinnedSite site)
    {
        if (!site.KeepAlive) { Unload(site); return; }
        // Страница остаётся в памяти; если её не держит попап, пусть живёт в браузере (скрытой).
        if (!_edge!.IsShowing(site) && site.View.Parent == null) Attach(site);
    }

    private void UpdateTrayBadge() => _tray.SetUnread(AllSites.Sum(s => s.Badge));

    private void ApplySidebarScale()
    {
        // Иконки в боковой панели — один в один как на всплывающей панели: те же размеры, расстояние, подсветка и счётчик.
        // Ресурсы и свойства меняются, только если значение другое (Theme.Set): настройки шлют изменения на каждое
        // движение ползунка, а замена ресурса — даже на такой же — перекладывала всю боковую панель.
        var res = Resources;
        var tile = Math.Clamp(_ui.TileSize, 24, 96);
        var icon = Math.Clamp(_ui.IconSize, 12, 64);
        Theme.Set(res, "SidebarTile", tile);
        Theme.Set(res, "SidebarIcon", icon);
        Theme.Set(res, "SidebarHighlight", icon + 8);
        Theme.Set(res, "SidebarCell", tile + Math.Clamp(_ui.TileGap, 0, 40));
        var badge = Math.Clamp(_ui.BadgeSize, 10, 28);
        Theme.Set(res, "SidebarBadge", badge);
        Theme.Set(res, "SidebarBadgeRadius", new CornerRadius(badge / 2));
        Theme.Set(res, "SidebarBadgeFont", Math.Round(badge * 0.57, 1));
        Theme.Set(res, "SidebarBadgeBorder", new Thickness(badge >= 14 ? 1.5 : 1));
        var panel = Color.FromRgb(0x11, 0x11, 0x11);
        Theme.SetBrush(res, "SidebarHoverBrush", EdgePanel.Lighten(panel, 26));
        Theme.SetBrush(res, "SidebarActiveBrush", EdgePanel.Lighten(panel, 44));
        Theme.Set(res, "SidebarAlign", _ui.SidebarAlign switch
        {
            SidebarAlign.Top => VerticalAlignment.Top,
            SidebarAlign.Center => VerticalAlignment.Center,
            _ => VerticalAlignment.Bottom,
        });

        // Загруженное приложение: полоска или приглушение незагруженных — так же, как на всплывающей панели.
        var bar = _ui.LoadedStyle == LoadedStyle.Bar;
        Theme.Set(res, "LoadedBarVisibility", bar ? Visibility.Visible : Visibility.Collapsed);
        Theme.Set(res, "UnloadedOpacity", bar ? 1.0 : 0.45);
        Theme.ApplyActiveLook(res, _ui, barAcross: false, highlight: icon + 8);
        UpdateMoreCell();

        // Цвет и угол счётчика непрочитанных — те же, что у всплывающей панели.
        Theme.SetBrush(res, "SidebarBadgeBrush", EdgePanel.ParseColor(_ui.BadgeColor, Color.FromRgb(0xE5, 0x48, 0x4D)));
        var (bh, bv, bm) = BadgeLayout.For(_ui.BadgeCorner, Math.Max(0, (tile - icon) / 2 - 6), 0);
        Theme.Set(res, "BadgeH", bh);
        Theme.Set(res, "BadgeV", bv);
        Theme.Set(res, "BadgeMargin", bm);

        // Вкладки: иконка сайта — того же размера, что на панели закладок; название — свой размер и цвет.
        Theme.Set(res, "TabIconSize", Math.Clamp(_ui.BookmarkIconPx, 12, 28));
        Theme.Set(res, "TabTextSize", Math.Clamp(_ui.TabTextSize, 9, 18));
        Theme.SetBrush(res, "TabTextBrush", EdgePanel.ParseColor(_ui.TabTextColor, Color.FromRgb(0xDD, 0xDD, 0xDD)));

        // Боковая панель выключена: от неё остаётся узкая полоса с кнопками настроек и уведомлений.
        SidebarApps.Visibility = _ui.ShowSidebar ? Visibility.Visible : Visibility.Collapsed;
        Sidebar.Width = _ui.ShowSidebar ? Math.Clamp(_ui.SidebarWidth, 44, 120) : 44;
        var k = Math.Clamp(_ui.SidebarScale, 0.5, 3);
        var oldK = Sidebar.LayoutTransform is ScaleTransform st ? st.ScaleX : 1;
        if (Math.Abs(oldK - k) > 0.0001)
        {
            var scale = Math.Abs(k - 1) < 0.001 ? Transform.Identity : new ScaleTransform(k, k);
            if (scale.CanFreeze) scale.Freeze();
            Sidebar.LayoutTransform = scale;
            ExtraBox.LayoutTransform = scale;
        }
        ExtraList.Width = Sidebar.Width;
        // Попап «⋯» выглядит как на всплывающей панели: её цвет, прозрачность и скругление, без обводки.
        var flyout = EdgePanel.ParseColor(_ui.PanelColor, Color.FromRgb(0x1B, 0x1B, 0x1F));
        flyout.A = (byte)Math.Round(255 * Math.Clamp(_ui.PanelOpacity, 0.05, 1));
        if (ExtraBox.Background is not SolidColorBrush eb || eb.Color != flyout) ExtraBox.Background = Theme.Frozen(flyout);
        ExtraBox.CornerRadius = new CornerRadius(Math.Min(_ui.PanelRadius, tile / 2.0 + 4));
        ApplyTint();
    }

    private bool SettingsOpen => SettingsPage.Visibility == Visibility.Visible;

    /// <summary>Вкладка настроек, которая показывалась последней (по ней видно, что вернулись на ту же вкладку).</summary>
    private BrowserTab? _settingsShownTab;

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>Настройки — обычная вкладка (адрес mybrowser://settings): уже открыта в этом окне — переходим на неё.</summary>
    private void OpenSettings() => OpenSettings(null);

    private void OpenSettings(string? url)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) ShowFromTray(null);
        var tab = _tabs.FirstOrDefault(t => t.IsSettings) ?? CreateSettingsTab(_active as BrowserTab);
        Activate(tab);
        if (UrlUtil.IsSiteData(url)) SettingsPage.ShowSiteDataPage(); // chrome://settings/siteData и т. п.
    }

    private BrowserTab CreateSettingsTab(BrowserTab? insertAfter = null)
    {
        // Страницы у вкладки настроек нет: её WebView2 не создаётся, вместо него показывается SettingsPage.
        var tab = new BrowserTab { ProfileName = MainProfile, IsSettings = true, Title = "Настройки", Url = UrlUtil.SettingsUrl, Icon = SettingsIcon };
        Attach(tab);
        var index = insertAfter != null ? _tabs.IndexOf(insertAfter) : -1;
        if (index >= 0) _tabs.Insert(index + 1, tab);
        else _tabs.Add(tab);
        return tab;
    }

    /// <summary>Закрывает вкладку настроек этого окна.</summary>
    private void CloseSettings()
    {
        if (_tabs.FirstOrDefault(t => t.IsSettings) is { } tab) CloseTab(tab);
    }

    /// <summary>Шестерёнка — иконка вкладки и закладки настроек.</summary>
    private static readonly ImageSource SettingsIcon = GlyphIcon("\uE713", Color.FromRgb(0xE6, 0xE6, 0xE6));

    private static ImageSource GlyphIcon(string glyph, Color color)
    {
        var text = new FormattedText(glyph, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            32, new SolidColorBrush(color), 1.0);
        var image = new DrawingImage(new GeometryDrawing(new SolidColorBrush(color), null, text.BuildGeometry(new Point(0, 0))));
        image.Freeze();
        return image;
    }

    /// <summary>Открыта вкладка настроек — страницы (отдельные окна поверх интерфейса) прячутся, видны настройки.</summary>
    private void ShowSettingsView(bool show)
    {
        if (show == SettingsOpen) return;
        if (show)
        {
            WireSettings();
            // Та же вкладка настроек, на которую вернулись с другой вкладки, — прокрутка остаётся; новая — с начала.
            var tab = _active as BrowserTab;
            SettingsPage.Load(_ui, keepScroll: tab != null && tab == _settingsShownTab);
            _settingsShownTab = tab;
            ContentHost.Visibility = Visibility.Hidden;
            SettingsPage.Visibility = Visibility.Visible;
        }
        else
        {
            SettingsPage.RememberScroll();
            SettingsPage.Visibility = Visibility.Collapsed;
            ContentHost.Visibility = Visibility.Visible;
        }
    }

    private void WireSettings()
    {
        if (_settingsWired) return;
        _settingsWired = true;
        SettingsPage.Host = this;
        SettingsPage.Changed += (ui, previewEdge) =>
        {
            var old = _ui;
            ui.BookmarkLastImportUtc = old.BookmarkLastImportUtc; // время импорта пишет только программа
            ui.BookmarksHintHidden = old.BookmarksHintHidden; // подсказку закрывают крестиком на панели, не в настройках
            ui.MutedSites = old.MutedSites; // «отключить звук насовсем» меняется в меню динамика на вкладке
            // Размеры попапа менеджера расширений запоминает сам попап.
            ui.ExtProWidth = old.ExtProWidth; ui.ExtProHeight = old.ExtProHeight;
            ui.ExtCompactWidth = old.ExtCompactWidth; ui.ExtCompactHeight = old.ExtCompactHeight;
            ui.DownloadsWidth = old.DownloadsWidth; ui.DownloadsHeight = old.DownloadsHeight;
            _ui = ui;
            // Ползунок шлёт изменения на каждое движение: внешний вид обновляем не чаще, чем раз в 80 мс,
            // а на диск пишем через полсекунды после последнего изменения (при выходе — сразу, см. FlushSettingsSave).
            _settingsOld ??= old;
            _settingsPreview |= previewEdge;
            _settingsApplyTimer.Stop();
            _settingsApplyTimer.Start();
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
        };
        SettingsPage.CloseRequested += CloseSettings;
    }

    /// <summary>Настройки до первого из ещё не применённых изменений (с ними сравниваем, что поменялось).</summary>
    private static UiSettings? _settingsOld;
    private static bool _settingsPreview;
    private static DispatcherTimer? _settingsApplyTimerField, _settingsSaveTimerField;
    // Таймеры создаются при первом изменении — в потоке интерфейса.
    private static DispatcherTimer _settingsApplyTimer => _settingsApplyTimerField ??= NewSettingsTimer(80, ApplyPendingSettings);
    private static DispatcherTimer _settingsSaveTimer => _settingsSaveTimerField ??= NewSettingsTimer(500, FlushSettingsSave);

    private static DispatcherTimer NewSettingsTimer(int ms, Action action)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => action();
        return timer;
    }

    /// <summary>Применяет накопленные изменения настроек ко всем окнам.</summary>
    private static void ApplyPendingSettings()
    {
        _settingsApplyTimer.Stop();
        if (_settingsOld is not { } old) return;
        var previewEdge = _settingsPreview;
        _settingsOld = null;
        _settingsPreview = false;
        if (old.BookmarkSync != _ui.BookmarkSync || old.BookmarkSyncFile != _ui.BookmarkSyncFile) _primaryWindow?.StartBookmarkSync();
        Theme.Apply(_ui);
        _edge?.Apply(_ui, preview: previewEdge);
        if (old.SmoothScroll != _ui.SmoothScroll || old.SmoothScrollMs != _ui.SmoothScrollMs
            || old.SmoothScrollStep != _ui.SmoothScrollStep || old.SmoothScrollDamp != _ui.SmoothScrollDamp) SmoothScroll.Apply(_ui);
        _tray.SetVisible(!_ui.HideTrayIcon);
        foreach (var w in AllWindows.ToList())
        {
            w.ApplySidebarScale();
            w.ApplyStartMode(old);
            if (old.StartUrl != _ui.StartUrl) { w._frameLocked = false; w._startLoadedAt = null; }
            w.UpdateTintTimer(); // окрашивание могли включить или выключить
            w.UpdateBookmarksBar();
            w.RenderSearchButtons();
            w.RenderExtensionsBar();
            if (old.BookmarkTextSize != _ui.BookmarkTextSize || old.BookmarkIconPx != _ui.BookmarkIconPx) w.RenderBookmarks();
            w.UpdateDownloadsButton();
        }
    }

    /// <summary>Сохраняет отложенные изменения настроек сейчас (по таймеру и при выходе из программы).</summary>
    private static void FlushSettingsSave()
    {
        var pending = _settingsSaveTimer.IsEnabled;
        _settingsSaveTimer.Stop();
        if (_settingsOld != null) ApplyPendingSettings();
        if (!pending) return;
        try { _primaryWindow?.SaveConfig(); }
        catch (Exception ex) { App.Log(ex); }
    }

    private void StartBookmarkSync() => _ = SyncBookmarksAsync();

    // ───────────────────────────── ISettingsHost ─────────────────────────────

    public IReadOnlyList<PinnedSite> MainApps => _sites;
    public IReadOnlyList<PinnedSite> ExtraAppsList => _extra.Items;
    public void AppsChanged() => SaveConfig();

    public void ExportData()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить все данные MyBrowser",
            Filter = "Архив zip|*.zip",
            FileName = $"MyBrowser-данные-{DateTime.Now:yyyy-MM-dd}.zip",
        };
        if (dialog.ShowDialog(this) != true) return;
        if (Dialogs.Choose(this, "Экспорт данных",
                "Чтобы сохранить входы в аккаунты и данные сайтов, браузер закроется, сохранит всё в архив и откроется снова.\n\n" +
                "В архиве будут ваши входы в аккаунты — храните его как пароль.", "Сохранить") != 0) return;
        RestartFor("--export", dialog.FileName);
    }

    public void ImportData()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Загрузить данные MyBrowser", Filter = "Архив zip|*.zip" };
        if (dialog.ShowDialog(this) != true) return;
        if (Dialogs.Choose(this, "Импорт данных",
                "Все текущие настройки, приложения и входы в аккаунты заменятся данными из архива. " +
                "Текущие данные не пропадут — они переедут в папку-копию рядом.\n\nБраузер закроется и откроется снова.", "Загрузить") != 0) return;
        RestartFor("--import", dialog.FileName);
    }

    /// <summary>Запускает программу заново для экспорта/импорта и штатно закрывает эту копию (профиль должен освободиться).</summary>
    private void RestartFor(string command, string path)
    {
        SaveConfig();
        FlushSaves(); // новая копия прочитает настройки с диска — всё должно быть дописано
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { ArgumentList = { command, path }, UseShellExecute = false });
        ExitApp();
    }

    public void RenameApp(PinnedSite site, string name)
    {
        site.Name = name;
        SaveConfig();
    }

    public void AppPreloadChanged(PinnedSite site)
    {
        if (site.Preload) EnsureLoaded(site);
        SaveConfig();
    }

    public void ResetPopups()
    {
        foreach (var s in AllSites) { s.Popup = null; s.SidebarPopup = null; }
        SaveConfig();
    }

    public void ReloadAllApps()
    {
        foreach (var s in AllSites) s.View.CoreWebView2?.Reload();
    }

    public void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", Store.Dir) { UseShellExecute = true });
        }
        catch { /* не критично */ }
    }

    public DateTime? DndUntil => IsDnd ? _dndUntilUtc : null;
    public void ClearNotifications() => _notifier?.ClearHistory();
    public void TestNotification() => _notifier?.Test();
    public void PlayNotificationSound(double volume) => _notifier?.PlaySound(volume);

    // ───────────────────────────── уведомления и «не беспокоить» ─────────────────────────────

    private bool IsDnd => _dndUntilUtc != null && _dndUntilUtc > DateTime.UtcNow;

    public void SetDnd(DateTime? untilUtc)
    {
        _dndUntilUtc = untilUtc;
        RequestSave();

        // Звук приложений глушим на время режима; счётчики на иконках продолжают считать.
        foreach (var s in AllSites)
        {
            if (s.View.CoreWebView2 != null) s.View.CoreWebView2.IsMuted = IsDnd;
        }
        foreach (var w in AllWindows)
        {
            w.UpdateBell();
            if (w.SettingsOpen) w.SettingsPage.RefreshPage();
        }
    }

    private void UpdateBell()
    {
        var on = IsDnd;
        BellPath.Fill = on ? (Brush)FindResource("MutedBrush") : (Brush)FindResource("TextBrush");
        BellSlash.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        string status;
        if (!on) status = "Не беспокоить: выключено";
        else if (_dndUntilUtc == DateTime.MaxValue) status = "Не беспокоить: пока не выключите";
        else status = "Не беспокоить: до " + _dndUntilUtc!.Value.ToLocalTime().ToString("HH:mm");
        BellButton.ToolTip = "Уведомления. " + status;
        DndStatus.Text = status;
        BuildDndChips();
    }

    /// <summary>Варианты «не беспокоить» — те же, что в настройках уведомлений.</summary>
    public static IEnumerable<(string Text, Func<DateTime?> Until)> DndOptions()
    {
        yield return ("Выкл.", () => null);
        yield return ("30 мин", () => DateTime.UtcNow.AddMinutes(30));
        yield return ("1 час", () => DateTime.UtcNow.AddHours(1));
        yield return ("До утра", () =>
        {
            var now = DateTime.Now;
            return (now.Hour < 9 ? now.Date.AddHours(9) : now.Date.AddDays(1).AddHours(9)).ToUniversalTime();
        });
        yield return ("Пока не выключу", () => DateTime.MaxValue);
    }

    private void BuildDndChips()
    {
        DndChips.Children.Clear();
        foreach (var (text, until) in DndOptions())
        {
            var chip = new RadioButton
            {
                Style = (Style)FindResource("Chip"),
                Content = text,
                GroupName = "dnd_bell",
                IsChecked = text == "Выкл." ? !IsDnd : false,
            };
            chip.Click += (_, _) => SetDnd(until());
            DndChips.Children.Add(chip);
        }
    }

    /// <summary>Когда закрылся попап уведомлений: щелчок по колокольчику при открытом попапе сначала уводит из него фокус.</summary>
    private DateTime _bellClosedAt;

    /// <summary>
    /// Попап уведомлений — отдельное окно без рамки, как история (NewHistoryWindow), а не WPF Popup: прозрачный Popup
    /// поверх страницы при открытии и при каждой своей перерисовке (наведение на строку) заставлял окно страницы
    /// перерисоваться — она мерцала. Содержимое описано в MainWindow.xaml внутри BellPopup и при первом открытии
    /// переезжает сюда. Окно при каждом открытии новое и закрывается (фокус после этого возвращается браузеру).
    /// </summary>
    private Window? _bellWindow;
    private UIElement? _bellContent;

    private void Bell_Click(object sender, RoutedEventArgs e)
    {
        if (_bellWindow != null) { CloseBell(); return; }
        // Попап только что закрылся от этого же щелчка (ушёл фокус) — значит, его закрывали, а не открывали.
        if (DateTime.UtcNow - _bellClosedAt < TimeSpan.FromMilliseconds(300)) return;
        UpdateBell();
        UpdateHistoryEmpty();
        if (_bellContent == null)
        {
            _bellContent = BellPopup.Child;
            BellPopup.Child = null;
        }
        // Прошлое окно ещё не успело закрыться (закрытие отложено) — содержимое забираем у него.
        if (_bellContent is FrameworkElement { Parent: Window old }) old.Content = null;
        var w = new Window
        {
            Owner = this, Title = "Уведомления", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, Content = _bellContent,
        };
        // Ушёл фокус — закрывается (как StaysOpen=False у попапа).
        w.Deactivated += (_, _) => { if (w == _bellWindow && w.OwnedWindows.Count == 0) CloseBell(); };
        w.PreviewKeyDown += (_, k) => { if (k.Key == Key.Escape) { k.Handled = true; CloseBell(); } };
        w.Closed += (_, _) =>
        {
            if (w.Content == _bellContent) w.Content = null; // содержимое понадобится следующему окну
            if (_bellWindow == w) _bellWindow = null;
        };
        _bellWindow = w;
        // Справа от колокольчика, верхом вровень с ним; не ниже окна браузера (снизу у содержимого поле для тени).
        _bellContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var height = _bellContent.DesiredSize.Height;
        var at = BellButton.TranslatePoint(new Point(BellButton.ActualWidth + 6, 0), RootGrid);
        var y = Math.Max(8, Math.Min(at.Y, RootGrid.ActualHeight - height + 6));
        var source = PresentationSource.FromVisual(RootGrid);
        var screen = RootGrid.PointToScreen(new Point(at.X, y));
        if (source?.CompositionTarget != null) screen = source.CompositionTarget.TransformFromDevice.Transform(screen);
        w.Left = screen.X;
        w.Top = screen.Y;
        w.Show();
        w.Activate();
    }

    private void CloseBell()
    {
        if (_bellWindow is not { } w) return;
        _bellWindow = null;
        _bellClosedAt = DateTime.UtcNow;
        // Закрытие — после текущего события: из обработчика Deactivated окно не закрыть.
        Dispatcher.BeginInvoke(() => { try { w.Close(); } catch { /* уже */ } });
    }

    private void UpdateHistoryEmpty()
    {
        var empty = _notifier == null || _notifier.History.Count == 0;
        HistoryEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e) => _notifier?.ClearHistory();

    private void HistoryItem_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not NotificationRecord r) return;
        CloseBell();
        if (FindSite(r.SiteId) is { } site) OpenFromNotification(site, null);
    }

    /// <summary>Уведомление приложения (из NotifyScript).</summary>
    private void OnAppNotification(PinnedSite site, string json)
    {
        // Страница только загрузилась и досылает уведомления о том, что пришло до неё, — не показываем.
        if (DateTime.UtcNow < site.NotifyQuietUntilUtc) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var id = root.GetProperty("id").GetInt32();
            var icon = root.TryGetProperty("icon", out var i) ? i.GetString() : null;
            var record = new NotificationRecord
            {
                SiteId = site.Id,
                App = site.Name,
                Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                Body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                Avatar = icon is { Length: > 0 and < 300_000 } ? icon : null,
                TimeUtc = DateTime.UtcNow,
            };
            _lastSiteNotice[site.Id] = DateTime.UtcNow;
            _notifier?.Show(record, site.Icon, () => OpenFromNotification(site, id));
        }
        catch (Exception ex) { App.Log(ex); /* испорченное сообщение страницы */ }
    }

    /// <summary>Уведомление обычной вкладки (Notification API самого WebView2).</summary>
    private async void OnTabNotification(PageHost host, CoreWebView2NotificationReceivedEventArgs e)
    {
        e.Handled = true; // своё окно уведомления вместо стандартного
        if (_notifier == null) return;
        if (DateTime.UtcNow < host.NotifyQuietUntilUtc) return; // старые сообщения сразу после загрузки страницы
        var deferral = e.GetDeferral();
        try
        {
            var n = e.Notification;
            var avatar = await LoadAvatarAsync(n.IconUri);
            var record = new NotificationRecord
            {
                SiteId = (host as PinnedSite)?.Id,
                App = host is PinnedSite ps ? ps.Name : UrlUtil.HostOf(e.SenderOrigin),
                Title = n.Title ?? "",
                Body = n.Body ?? "",
                Avatar = avatar,
                TimeUtc = DateTime.UtcNow,
            };
            if (host is PinnedSite noticed) _lastSiteNotice[noticed.Id] = DateTime.UtcNow;
            n.ReportShown();
            _notifier.Show(record, host.Icon, () =>
            {
                try { n.ReportClicked(); } catch { /* страница закрыта */ }
                if (host is PinnedSite site) OpenFromNotification(site, null);
                else if (host is BrowserTab tab && WindowOf(tab) is { } w) { w.ShowThisWindow(); w.Activate(tab); }
            });
        }
        catch (Exception ex) { App.Log(ex); /* уведомление необязательно */ }
        finally { deferral.Complete(); }
    }

    /// <summary>Один клиент на все аватарки: новый на каждое уведомление — новое соединение и лишние сокеты.</summary>
    private static readonly System.Net.Http.HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    private static async Task<string?> LoadAvatarAsync(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return uri.Length < 300_000 ? uri : null;
        if (!uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var bytes = await AvatarHttp.GetByteArrayAsync(uri);
            if (bytes.Length > 220_000) return null;
            return "data:image/png;base64," + Convert.ToBase64String(bytes);
        }
        catch { return null; }
    }

    /// <summary>Щелчок по уведомлению: открыть приложение (попапом) и сообщить странице, на что щёлкнули.</summary>
    private void OpenFromNotification(PinnedSite site, int? id)
    {
        var onScreen = IsVisible && !_inTray && WindowState != WindowState.Minimized;
        _edge?.OpenAnywhere(site, onScreen);
        if (id != null) site.View.CoreWebView2?.PostWebMessageAsString("notifyclick|" + id);
    }

    // ───────────────────────────── окрашивание рамки окна ─────────────────────────────

    // Как в Яндекс Браузере: боковая и верхняя панели — одна рамка вокруг страницы, а её фон — сама страница,
    // растянутая на всё окно, сильно размытая и затемнённая. Видны только края, поэтому рамка продолжает страницу
    // и цвета плавно перетекают из верхней панели в боковую. Картинку обновляет снимок открытой страницы.
    private readonly DispatcherTimer _tintTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private bool _sampling;
    private int _tintGeneration;
    private BitmapSource? _frameImage;
    private bool _frameLight;
    private bool _frameFrontA;

    private static readonly Color SidebarBase = Color.FromRgb(0x11, 0x11, 0x11);

    /// <summary>
    /// Окрашивание после переключения или загрузки страницы: несколько замеров подряд (сразу и чуть позже),
    /// потому что страница дорисовывается не мгновенно. Новый вызов отменяет старую серию.
    /// </summary>
    private void QueueTint()
    {
        var generation = ++_tintGeneration;
        ApplyTint();
        Dispatcher.BeginInvoke(async () =>
        {
            foreach (var delay in new[] { 60, 350, 900, 2000 })
            {
                await Task.Delay(delay);
                if (generation != _tintGeneration) return;
                await SampleTintAsync();
            }
        });
    }

    private async Task SampleTintAsync()
    {
        // Фон рамки берётся только со стартовой вкладки и один раз: когда она загрузилась и дорисовалась, снимок фиксируется
        // и больше не меняется при переключении вкладок. Последний снимок хранится в frame.png в файлах профиля — с ним рамка
        // окрашена сразу при запуске, а за сеанс он один раз обновляется (вдруг сменились обои стартовой страницы).
        if (_frameLocked || _ui.SidebarTint <= 0.001 || _sampling || !IsVisible || WindowState == WindowState.Minimized || SettingsOpen || _fullscreen) return;
        if (_active is not BrowserTab { IsNewTab: true } || _startLoadedAt == null) return;
        var settled = DateTime.UtcNow - _startLoadedAt.Value > TimeSpan.FromSeconds(2.5);
        var cw = _active?.View.CoreWebView2;
        if (cw == null || _active!.View.Visibility != Visibility.Visible) return;
        _sampling = true;
        try
        {
            byte[] jpeg;
            using (var ms = new MemoryStream())
            {
                await cw.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
                if (ms.Length == 0) return;
                jpeg = ms.ToArray();
            }
            var host = _active;

            // Разбор снимка и размытие — в фоне: поток интерфейса на это время не занят (раньше раз в 1,5 с подтормаживало).
            var shot = await Task.Run(() => DecodeFrame(jpeg));
            if (shot is not { } frame) return;
            var (px, w, h, light) = frame;
            // Пока снимок разбирался, могли переключить вкладку или зафиксировать рамку.
            if (_frameLocked || _active != host || _active is not BrowserTab { IsNewTab: true }) return;

            // Светлая страница или нет — меняем, только когда страница дорисовалась или два замера подряд сказали одно и то же:
            // иначе пока страница грузится (сначала белая, потом с обоями) рамка то пропадает, то появляется — мигает.
            if (settled || light == _lastLightReading) _frameLight = light;
            _lastLightReading = light;

            // Страница не изменилась (снимки отличаются только шумом сжатия) — картинку не трогаем, чтобы рамка не мерцала.
            if (settled)
            {
                _frameLocked = true;
                _tintTimer.Stop();
            }
            if (_framePixels != null && _framePixels.Length == px.Length && Difference(_framePixels, px) < 10)
            {
                ApplyTint();
                return;
            }
            _framePixels = px;
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
            image.Freeze();
            _frameImage = image;
            ShowFrameImage(image);
            ApplyTint();
            if (settled) SaveFrameCache(image);
        }
        catch { /* страница ещё не готова — попробуем позже */ }
        finally { _sampling = false; }
    }

    private bool? _lastLightReading;

    /// <summary>Снимок страницы → маленькая размытая картинка рамки (в фоновом потоке). light — края страницы светлые.</summary>
    private static (byte[] Px, int W, int H, bool Light)? DecodeFrame(byte[] jpeg)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = new MemoryStream(jpeg);
        bi.DecodePixelWidth = 48;
        bi.EndInit();
        bi.Freeze();
        var src = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        if (w < 4 || h < 4) return null;
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);

        // Белая (светлая) страница рамку не окрашивает: проверяем края, которые и видны в рамке.
        double lum = 0;
        var n = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                if (x > 2 && y > 2) continue;
                var o = (y * w + x) * 4;
                lum += (0.0722 * px[o] + 0.7152 * px[o + 1] + 0.2126 * px[o + 2]) / 255;
                n++;
            }
        var light = n > 0 && lum / n > 0.6;

        BoxBlur(px, w, h, 1);
        BoxBlur(px, w, h, 1);
        return (px, w, h, light);
    }

    /// <summary>Окно уже запущено и окрашивание рамки может понадобиться (у основного — после StartAsync).</summary>
    private bool _tintEnabled;

    /// <summary>
    /// Таймер замеров рамки идёт, только пока он нужен: открыта стартовая вкладка, окрашивание включено и рамка ещё
    /// не зафиксирована. В остальное время он раз в 1,5 с просыпался впустую.
    /// </summary>
    private void UpdateTintTimer()
    {
        var needed = _tintEnabled && !_frameLocked && _ui.SidebarTint > 0.001 && _active is BrowserTab { IsNewTab: true };
        if (needed == _tintTimer.IsEnabled) return;
        if (needed) _tintTimer.Start();
        else _tintTimer.Stop();
    }

    private byte[]? _framePixels;
    private bool _frameLocked;
    private DateTime? _startLoadedAt;

    private const string FrameCacheFile = "frame.png";

    private void LoadFrameCache()
    {
        try
        {
            if (_files?.Read(FrameCacheFile) is not { } bytes) return;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = new MemoryStream(bytes);
            bi.EndInit();
            bi.Freeze();
            _frameImage = bi;
            _frameLight = false;
            _lastLightReading = null;
            ShowFrameImage(bi);
            ApplyTint();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { UpdateTintTimer(); }
    }

    private void SaveFrameCache(BitmapSource image)
    {
        try
        {
            if (_files == null) return;
            if (_frameLight) { _files.Delete(FrameCacheFile); return; }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            _files.Write(FrameCacheFile, ms.ToArray());
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Наибольшая разница яркости между снимками (по каналам, 0–255).</summary>
    private static int Difference(byte[] a, byte[] b)
    {
        var max = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if ((i & 3) == 3) continue;
            var d = Math.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    /// <summary>Размытие маленькой картинки: при растяжении на окно получаются мягкие градиенты без ступенек.</summary>
    private static void BoxBlur(byte[] px, int w, int h, int r)
    {
        var tmp = new byte[px.Length];
        for (var pass = 0; pass < 2; pass++)
        {
            var from = pass == 0 ? px : tmp;
            var to = pass == 0 ? tmp : px;
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    int b = 0, g = 0, rr = 0, c = 0;
                    for (var d = -r; d <= r; d++)
                    {
                        var xx = pass == 0 ? Math.Clamp(x + d, 0, w - 1) : x;
                        var yy = pass == 0 ? y : Math.Clamp(y + d, 0, h - 1);
                        var o = (yy * w + xx) * 4;
                        b += from[o]; g += from[o + 1]; rr += from[o + 2]; c++;
                    }
                    var t = (y * w + x) * 4;
                    to[t] = (byte)(b / c); to[t + 1] = (byte)(g / c); to[t + 2] = (byte)(rr / c); to[t + 3] = 255;
                }
        }
    }

    /// <summary>Новая картинка рамки плавно проявляется поверх старой.</summary>
    private void ShowFrameImage(BitmapSource image)
    {
        // Старая картинка остаётся непрозрачной, новая проявляется поверх неё — сквозь них не просвечивает тёмная подложка.
        var (front, back) = _frameFrontA ? (FrameImageA, FrameImageB) : (FrameImageB, FrameImageA);
        front.BeginAnimation(OpacityProperty, null);
        front.Opacity = 1;
        Panel.SetZIndex(front, 0);
        Panel.SetZIndex(back, 1);
        back.Source = image;
        back.BeginAnimation(OpacityProperty, null);
        back.Opacity = 0;
        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(280));
        fade.Completed += (_, _) =>
        {
            if (back.Source == image) front.Opacity = 0;
        };
        back.BeginAnimation(OpacityProperty, fade);
        _frameFrontA = !_frameFrontA;
    }

    /// <summary>
    /// Сила окрашивания: затемнение поверх картинки. В полную силу — на стартовой вкладке; на обычных сайтах и в приложениях —
    /// едва заметно; светлые страницы не окрашивают совсем.
    /// </summary>
    private void ApplyTint()
    {
        // На стартовой вкладке рамка — её градиент (снимок), на остальных — сплошной цвет из настроек.
        var k = Math.Clamp(_ui.SidebarTint, 0, 1);
        var visible = _frameImage != null && !_frameLight && k > 0.001;
        var show = visible ? Math.Clamp(0.12 + k * 1.05, 0, 1) : 0;
        var onStart = _active is BrowserTab { IsNewTab: true };
        var time = TimeSpan.FromMilliseconds(220);
        // Анимацию запускаем, только если цель другая: ApplyTint зовут часто (каждый замер, переключение, настройки),
        // и каждая новая анимация перерисовывала весь фон окна заново — рамка подёргивалась.
        var shade = 1 - show;
        if (_shadeTarget is not { } st || Math.Abs(st - shade) > 0.001)
        {
            _shadeTarget = shade;
            FrameShade.BeginAnimation(OpacityProperty, new DoubleAnimation(shade, time) { EasingFunction = TintEase });
        }
        var color = EdgePanel.ParseColor(_ui.FrameColor, SidebarBase);
        if (FrameSolid.Background is not SolidColorBrush old || old.Color != color) FrameSolid.Background = Theme.Frozen(color);
        var solid = onStart ? 0.0 : 1.0;
        if (_solidTarget != solid)
        {
            _solidTarget = solid;
            FrameSolid.BeginAnimation(OpacityProperty, new DoubleAnimation(solid, time) { EasingFunction = TintEase });
        }
    }

    private static readonly CubicEase TintEase = MakeTintEase();
    private static CubicEase MakeTintEase() { var e = new CubicEase(); e.Freeze(); return e; }
    private double? _shadeTarget, _solidTarget;

    // ───────────────────────────── вкладки: обработчики ─────────────────────────────

    private void NewTab_Click(object sender, RoutedEventArgs e) => _ = OpenStartAsync();

    private BrowserTab? _tabDrag;
    private double _tabDragStartX;
    private bool _tabDragging;

    /// <summary>Нажали на вкладку: она открывается, а если потянуть в сторону — переезжает на другое место.</summary>
    private void Tab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BrowserTab tab) return;
        Activate(tab);
        _tabDrag = tab;
        _tabDragging = false;
        _tabDragStartX = e.GetPosition(TabsList).X;
        _tabGrabX = sender is FrameworkElement fe ? e.GetPosition(fe).X : 20;
        TabsList.CaptureMouse(); // захват у списка, а не у вкладки: при перестановке вкладка пересоздаётся
        e.Handled = true;
    }

    private void TabsList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDrag == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndTabDrag(); return; }
        var x = e.GetPosition(TabsList).X;
        var y = e.GetPosition(TabsList).Y;
        if (!_tabDragging && Math.Abs(x - _tabDragStartX) < 8 && Math.Abs(y - TabsList.ActualHeight / 2) < 20) return;
        _tabDragging = true;
        _tabDrag.IsDragged = true;
        // Вкладку тянут вниз из полосы вкладок — её вынесут в отдельное окно (см. DropTabOutside), переставлять не нужно.
        var outside = y < -30 || y > TabsList.ActualHeight + 30;
        MoveTabGhost(outside);
        if (outside) return;
        var width = TabWidth;
        var from = _tabs.IndexOf(_tabDrag);
        var to = Math.Clamp((int)(x / width), 0, _tabs.Count - 1);
        if (from >= 0 && to != from)
        {
            _tabs.Move(from, to);
            UpdateTabDividers();
        }
    }

    private void EndTabDrag()
    {
        Mouse.OverrideCursor = null;
        if (_tabDrag != null) _tabDrag.IsDragged = false;
        _tabGhost?.Close();
        _tabGhost = null;
        _tabDrag = null;
        _tabDragging = false;
        if (TabsList.IsMouseCaptured) TabsList.ReleaseMouseCapture();
    }

    private void Tab_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && (sender as FrameworkElement)?.DataContext is BrowserTab tab)
            CloseTab(tab);
    }

    private void Tab_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BrowserTab tab) return;
        e.Handled = true;
        ShowTabMenu(tab);
    }

    private void TabClose_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BrowserTab tab) CloseTab(tab);
    }

    // ───────────────────────────── клавиатура ─────────────────────────────

    /// <summary>Во вкладке только что нажали среднюю кнопку или Ctrl+щелчок: новое окно от неё открывается в фоне.</summary>
    private static PageHost? _backgroundOpenHost;
    private static DateTime _backgroundOpenUntil;

    private void OnWebMessage(PageHost host, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? message;
        try { message = e.TryGetWebMessageAsString(); } catch { return; }
        if (message == null) return;

        if (HandleSelectionMessage(host, message)) return;
        if (HandleExtensionMessage(host, message)) return;

        if (message == "bgopen")
        {
            _backgroundOpenHost = host;
            _backgroundOpenUntil = DateTime.UtcNow.AddSeconds(3);
            return;
        }

        if (message.StartsWith("badge|"))
        {
            if (host is PinnedSite site && int.TryParse(message.AsSpan(6), out var n))
            {
                site.ScriptBadge = n;
                site.UpdateBadge();
                UpdateTrayBadge();
                WatchBadge(site);
            }
            return;
        }

        if (message.StartsWith("notify|"))
        {
            if (host is PinnedSite site) OnAppNotification(site, message[7..]);
            return;
        }

        if (message.StartsWith("hk|"))
        {
            var p = message.Split('|');
            if (p.Length == 5) TryProfileHotkey(Hotkey.FromPage(p[1] == "1", p[2] == "1", p[3] == "1", p[4]));
            return;
        }

        if (host != _active) return;
        if (message.StartsWith("sc|")) OnPageShortcut(message[3..]);
    }

    // ───────────────────────────── полноэкранное видео ─────────────────────────────

    private void OnFullScreen(PageHost host, bool on)
    {
        if (host != _active) return;
        var chrome = WindowChrome.GetWindowChrome(this);

        if (on && !_fullscreen)
        {
            _fullscreen = true;
            _prevStyle = WindowStyle;
            _prevState = WindowState;
            _prevBounds = RestoreBounds;
            _prevPlacement = Native.GetPlacement(this);
            Sidebar.Visibility = Corner.Visibility = TitleBar.Visibility = ToolBar.Visibility = SidebarBg.Visibility = Visibility.Collapsed;
            BookmarksBar.Visibility = Visibility.Collapsed;
            TitleRow.Height = new GridLength(0);
            if (chrome != null) { chrome.CaptionHeight = 0; chrome.ResizeBorderThickness = new Thickness(0); }
            ContentHost.Margin = new Thickness(0);
            ApplyContentCorner(host.View, round: false);
            ContentBg.CornerRadius = new CornerRadius(0);
            // Окно без рамки размером ровно с монитор — Windows считает его полноэкранным и прячет панель задач.
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            // Развёрнутое окно становится обычным сразу размером с монитор — одним шагом. Раньше оно сначала
            // возвращалось к прежнему оконному размеру и только потом растягивалось: окно заметно мигало.
            var m = Native.MonitorOf(Native.Handle(this));
            if (m != null && WindowState == WindowState.Maximized) Native.ShowNormalAt(this, m.Bounds);
            else
            {
                if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
                if (m != null) Native.MoveOnly(this, m.Bounds.Left, m.Bounds.Top, m.Bounds.Width, m.Bounds.Height);
            }
        }
        else if (!on && _fullscreen)
        {
            _fullscreen = false;
            Sidebar.Visibility = Corner.Visibility = TitleBar.Visibility = ToolBar.Visibility = SidebarBg.Visibility = Visibility.Visible;
            if (chrome != null) chrome.ResizeBorderThickness = new Thickness(6);
            UpdateTopLayout();
            UpdateBookmarksBar();
            WindowStyle = _prevStyle;
            ResizeMode = ResizeMode.CanResize;
            if (_prevPlacement is { } placement)
            {
                // Прежнее место и «развёрнуто» — одним шагом: без промежуточного оконного вида перед разворачиванием.
                placement.showCmd = _prevState == WindowState.Maximized ? 3 /* SW_MAXIMIZE */ : 1 /* SW_SHOWNORMAL */;
                Native.SetPlacement(this, placement);
                if (WindowState != _prevState) WindowState = _prevState;
            }
            else
            {
                if (!_prevBounds.IsEmpty && _prevState != WindowState.Maximized)
                {
                    Left = _prevBounds.Left;
                    Top = _prevBounds.Top;
                    Width = _prevBounds.Width;
                    Height = _prevBounds.Height;
                }
                WindowState = _prevState;
            }
            _prevPlacement = null;
            OnStateChanged(this, EventArgs.Empty);
            ContentBg.CornerRadius = new CornerRadius(ContentCornerRadius, 0, 0, 0);
            ApplyContentCorner(host.View);
        }
    }
}

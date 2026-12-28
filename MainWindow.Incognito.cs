using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

// Окна инкогнито (docs/ARCHITECTURE.md, п. 69). Такое окно — дополнительное, но не профиля: страницы открывает сессия инкогнито
// (IncognitoSession), смена профиля его не закрывает, оно не запоминается и само ничего не запоминает. Закладки, приложения и разрешения расширений — открытого
// профиля. Программа сама в него ничего не открывает: Focused и Regular его не видят.
// Вкладка инкогнито бывает и в обычном окне (п. 70): пока она открыта, окно показывает её загрузки и расширения, прячет её название с
// панели задач, а набранное в строке адреса остаётся в инкогнито (ActiveContext).
public sealed partial class MainWindow
{
    /// <summary>Заголовок всех окон инкогнито: на панели задач и в Alt+Tab — ни сайта, ни программы.</summary>
    internal static readonly string IncognitoTitle = L.T("incognito.title");

    /// <summary>
    /// Владелец страниц окна инкогнито или окна другого профиля (MainWindow.ProfileWindow.cs); null — окно обычное, открытого профиля. Меняется
    /// только после падения движка.
    /// </summary>
    private TabContext? _owner;
    internal bool IsIncognito => _owner is { IsIncognito: true };
    /// <summary>Окно открытого профиля: сохраняется, и программа сама открывает страницы только в таком.</summary>
    internal bool IsRegular => _owner == null;
    /// <summary>Место этого окна у его владельца: <see cref="IncognitoSession.Enter"/> или <see cref="OtherProfile.Enter"/>.</summary>
    private object? _seat;

    /// <summary>Сессия инкогнито, страница которой сейчас открыта в окне: в обычном — когда открыта вкладка инкогнито; null — страница профиля.</summary>
    private TabContext? ActiveIncognito => IsIncognito ? _owner : (_active is { IsSettings: false, Context: { IsIncognito: true } context } ? context : null);

    /// <summary>Чья страница открыта. Ей принадлежит то, что человек делает с ней из окна: набранный адрес, поиск, ссылка на программу.</summary>
    private TabContext ActiveContext => ActiveIncognito ?? ActiveOther ?? WindowContext;

    /// <summary>Вкладки инкогнито в обычном окне: каждая сама держит сессию.</summary>
    private List<BrowserTab> IncognitoTabs => IsIncognito ? [] : _strip.Tabs.Where(t => !t.IsSettings && t.Context.IsIncognito).ToList();

    /// <summary>Кто уйдёт из сессии вместе с этим окном.</summary>
    private IEnumerable<object> SessionSeats => IsIncognito && _seat is { } seat ? [seat] : IncognitoTabs;

    /// <summary>Окна открытого профиля — все, кроме инкогнито и окон других профилей.</summary>
    private static IEnumerable<MainWindow> Regular => All.Where(w => w.IsRegular);

    /// <summary>Ни одного обычного окна не видно (все в трее).</summary>
    private static bool RegularHidden => Regular.All(w => w._closed || !w.AppWindow.IsVisible);

    /// <summary>Окно, с которым сейчас работают, — любое, и инкогнито, и другого профиля. Для вопросов программы и места нового окна; открывать в нём — нельзя.</summary>
    internal static MainWindow? FocusedAny => _lastActive is { _closed: false } w && w.AppWindow.IsVisible ? w : Focused;

    /// <summary>
    /// Окно для страниц этого владельца, когда своего окна у них нет: у инкогнито и другого профиля — то, где они уже есть (лучше их собственное),
    /// у открытого — обычное.
    /// </summary>
    private static MainWindow? HostFor(TabContext context)
    {
        if (context.Kind == PageOwnerKind.OpenProfile) return Focused;
        // Профиль сравнивается сам, а не его владелец: после падения движка владелец уже новый.
        bool Own(MainWindow w) => !w._closed && (context.Other is { } other ? w._owner?.Other?.Profile == other.Profile : w.IsIncognito);
        bool Has(MainWindow w) => Own(w) || !w._closed && w._strip.Tabs.Any(t => t.Context == context);
        return FocusedAny is { } w && Has(w) ? w : All.LastOrDefault(Own) ?? All.LastOrDefault(Has) ?? Focused;
    }

    /// <summary>Инкогнито открывают: дальше в open-trace.log — сколько прошло до каждого шага, без адресов и названий.</summary>
    private static void TraceIncognito() => OpenTrace.Begin(IncognitoSession.Current == null ? "открытие инкогнито: новая сессия" : "открытие инкогнито: сессия уже идёт");

    private static void OpenIncognito(MainWindow? from) => OpenWindow(from, incognito: true);

    // ───────────────────────────── ссылка в инкогнито ─────────────────────────────

    /// <summary>«Открыть в окне инкогнито» — всегда новое окно.</summary>
    private void OpenInIncognitoWindow(string url) => OpenWindow(this, [url], incognito: true);

    /// <summary>«Открыть во вкладке инкогнито» — в этом окне, после <paramref name="after"/> (без неё — после открытой), сразу на экране.</summary>
    private void OpenInIncognitoTab(string url, BrowserTab? after = null)
    {
        if (_closed || Session.Profile == null || App.IsExiting || App.IsSwitching) return;
        if (IsOther) // в окне другого профиля — только его вкладки
        {
            if (Focused is not { _closed: false } window) return;
            window.BringToFront();
            window.OpenInIncognitoTab(url);
            return;
        }
        TraceIncognito();
        var seat = new object(); // держит новую сессию, пока у неё нет ни одной вкладки
        try { OpenTab(url, IncognitoSession.Enter(seat), activate: true, after: after); }
        catch (Exception ex)
        {
            // В профиле вместо инкогнито не открывать никогда.
            Journal.Log(ex);
            SayIncognitoFailed(this);
        }
        finally { IncognitoSession.Leave(seat); }
    }

    private static void SayIncognitoFailed(MainWindow? window)
    {
        window ??= FocusedAny ?? Primary;
        window?.RevealForDialog();
        _ = window?._dialogs.ForPage().Info(L.T("incognito.failed_title"), L.T("incognito.failed_text"));
    }

    /// <summary>
    /// Открыли другую страницу: окно показывает то, что относится к её владельцу, — его загрузки и кнопки его расширений.
    /// </summary>
    private void ShowOwnerParts()
    {
        ShowExtensionButtons();
        if (_watchedDownloads == WindowDownloads) return;
        WatchDownloads();
        UpdateDownloadsButton();
    }

    /// <summary>Профиль выбрали в меню или сочетанием. Окно инкогнито и окно другого профиля остаются как есть, поэтому выбранный показывается в обычном.</summary>
    /// <param name="showRegular">Выбирали не в обычном окне: его надо показать.</param>
    private static async Task ChooseProfileAsync(ProfileInfo p, bool showRegular)
    {
        try
        {
            await App.SwitchProfileAsync(p);
            if (showRegular && Session.Profile == p && !App.IsExiting) Focused?.BringToFront();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── смена профиля ─────────────────────────────

    /// <summary>
    /// Профиль закрыли или открыли: в окнах инкогнито и других профилей меняется только то, что было его, — закладки, приложения, табло. Без ожиданий: закрытие и
    /// открытие укладываются в один кадр.
    /// </summary>
    internal static void ProfileChangedInIncognito()
    {
        _ = IncognitoSession.RefreshExtensionsAsync();
        var windows = All.Where(w => !w.IsRegular && !w._closed).ToList();
        if (windows.Count == 0) return;
        foreach (var w in windows)
            try { w.ShowProfileParts(); }
            catch (Exception ex) { Journal.Log(ex); }
        if (Session.Profile != null) TabloPage.ProfileChanged();
        // Обычно новый профиль открывается следом. Не открылся (меняют пароль) — табло прежнего на экране не остаётся.
        else UiThread.Post(() => { if (Session.Profile == null && !App.IsExiting) TabloPage.ProfileChanged(); });
    }

    private void ShowProfileParts()
    {
        HideSuggestions();
        CloseBookmarkPanels();
        var opened = Session.Profile != null;
        if (!opened) _dialogs?.Dismiss(keepPages: true); // в окне-вопросе может быть закладка закрытого профиля; вопросы страниц — не его
        _sites = AppsHere;
        RebuildSidebar();
        RenderBookmarks(force: true);
        UpdateStar();
        RenderExtensionsBar();
        if (!opened) return;
        var loaded = _startLoadedAt;
        OpenFrame(); // обои табло — тоже профиля
        _startLoadedAt = loaded;
        QueueTint();
    }

    // ───────────────────────────── закрытие ─────────────────────────────

    /// <summary>Окна профиля сейчас закроются вместе со своими вкладками инкогнито.</summary>
    internal static void ProfileIsClosing() => IncognitoSession.CancelDownloadsWithout(Regular.SelectMany(w => w.IncognitoTabs));

    private static bool _asking;

    /// <summary>Закрывают последнее окно, где есть инкогнито, а загрузка не закончена: true — окно пока остаётся, вопрос задан.</summary>
    private bool AsksBeforeClose() => AsksBefore(SessionSeats, () => { if (!_closed) Close(); });

    /// <summary>Эти уйдут из сессии, и она кончится, а загрузка не закончена: true — вопрос задан, <paramref name="close"/> будет, если согласятся.</summary>
    private bool AsksBefore(IEnumerable<object> leaving, Action close)
    {
        if (App.IsExiting || !IncognitoSession.HasDownloads || !IncognitoSession.EndsWithout(leaving)) return false;
        Ask(this, close);
        return true;
    }

    /// <summary>
    /// Меняют профиль: вкладки инкогнито закроются вместе с окнами. Последние, а загрузка не закончена — вопрос; false — профиль не менять.
    /// </summary>
    internal static async Task<bool> MayLeaveProfileAsync()
    {
        if (!IncognitoSession.HasDownloads || !IncognitoSession.EndsWithout(Regular.SelectMany(w => w.IncognitoTabs))) return true;
        return FocusedAny is not { } window || await AskAsync(window);
    }

    /// <summary>«Выйти из программы» в меню и в трее: незаконченная загрузка инкогнито пропала бы без следа — список её не помнит.</summary>
    private void AskAndExit()
    {
        if (IncognitoSession.HasDownloads && IncognitoSession.Current is { } context) Ask(HostFor(context) ?? this, App.ExitApp);
        else App.ExitApp();
    }

    private static async void Ask(MainWindow window, Action close)
    {
        try { if (await AskAsync(window)) close(); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <returns>true — «Прервать и закрыть». Вопрос уже на экране — второго нет, ответ «нет».</returns>
    private static async Task<bool> AskAsync(MainWindow window)
    {
        if (_asking) return false;
        _asking = true;
        try
        {
            window.RevealForDialog();
            return await window._dialogs.ForPage().Ask(L.T("incognito.downloads_title"),
                L.T("incognito.downloads_text"), 420,
                L.T("incognito.keep_open_button"), L.T("incognito.close_anyway_button")) == 1;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return false;
        }
        finally { _asking = false; }
    }

    /// <summary>Выход из программы: закрыть окна и вкладки инкогнито, окна других профилей (их профили запечатываются) и немного подождать, пока их папка удалится. Окна уже спрятаны.</summary>
    internal static async Task EndIncognitoAsync()
    {
        IncognitoSession.CancelDownloadsWithout(All.SelectMany(w => w.SessionSeats));
        foreach (var w in All.Where(w => !w._closed).ToList())
            try
            {
                if (!w.IsRegular) w.Close();
                else w.DropIncognitoTabs();
            }
            catch (Exception ex) { Journal.Log(ex); }
        await IncognitoSession.EndedAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>Окно закрыли (<see cref="HideInsteadOfClose"/>), но оно только спрятано: на месте открытой вкладки инкогнито — обычная.</summary>
    private void CloseIncognitoTabs()
    {
        foreach (var tab in IncognitoTabs.OrderBy(t => t == _active)) // открытая — последней: иначе открывались бы её соседки по инкогнито
            try { CloseTabNow(tab); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Программа закрывается: другую вкладку на место открытой уже не открывать.</summary>
    private void DropIncognitoTabs()
    {
        foreach (var tab in IncognitoTabs)
        {
            _recent.Remove(tab);
            if (_active == tab) _active = null;
            RemoveTab(tab);
        }
    }

    // ───────────────────────────── падение движка ─────────────────────────────

    /// <summary>Движок инкогнито упал: окна и вкладки переходят в новую сессию и открываются в ней заново.</summary>
    internal static void MoveIncognito(TabContext dead, TabContext next)
    {
        foreach (var w in All.ToList())
            try
            {
                if (w._owner == dead) w.MoveToSession(next);
                else if (!w._closed && w.IsRegular) w.MoveTabsToSession(dead, next);
            }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Вкладки инкогнито (или другого профиля) обычного окна: каждая — на своём месте, загрузится, когда её откроют. Вкладки профиля не трогаются.</summary>
    private void MoveTabsToSession(TabContext dead, TabContext next)
    {
        using var instantly = Motion.Instantly();
        foreach (var old in _strip.Tabs.Where(t => !t.IsSettings && t.Context == dead).ToList())
        {
            if (!IsSaved(old.Url)) // пустая: открывать заново нечего
            {
                CloseTabNow(old);
                continue;
            }
            var tab = new BrowserTab(next) { Url = old.Url, Title = old.Title, PendingUrl = old.Url, Reaction = old.Reaction, Owner = this };
            Hold(tab); // раньше, чем уйдёт прежняя: сессия не кончается
            _pages.Children.Add(tab.View);
            _strip.Add(tab, _strip.Tabs.ToList().IndexOf(old) + 1);
            _strip.SetIcon(tab, old.Icon.Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage);
            if (_recent.IndexOf(old) is >= 0 and var i) _recent[i] = tab;
            if (_active == old) Activate(tab);
            RemoveTab(old);
        }
    }

    /// <summary>Окно целиком переходит к новому владельцу взамен упавшего: инкогнито или другого профиля.</summary>
    private void MoveToSession(TabContext next)
    {
        if (_closed) return;
        var dead = _owner?.Other;
        if (_seat != null) next.Other?.Enter(_seat); // раньше, чем уйдёт от прежнего; у инкогнито место в сессии остаётся то же
        try { ReopenIn(next); }
        finally
        {
            _owner = next;
            if (_seat != null) dead?.Leave(_seat);
        }
    }

    private void ReopenIn(TabContext next)
    {
        using var instantly = Motion.Instantly();
        var kept = _strip.Tabs.Where(t => !t.IsSettings && IsSaved(t.Url)).ToList();
        var active = _active != null ? kept.IndexOf(_active) : -1;
        var tabs = kept.Select(t => new TabState { Id = t.Id, Url = t.Url, Title = t.Title, Reaction = t.Reaction }).ToList();
        // Как при закрытии профиля: сначала «ничего не открыто», потом закрываются страницы.
        var home = _home;
        _home = null;
        _recent.Clear();
        Activate(null);
        _home = home;
        ReleasePages();
        _owner = next;
        WatchDownloads();
        UpdateDownloadsButton();
        var fresh = CreateHome();
        StartOpening();
        OpenFrame();
        RestoreTabs(tabs, active);
        _ = StartHomeAsync(fresh);
    }

    internal static void SayIncognitoBroken(TabContext context) => _ = HostFor(context)?._dialogs.ForPage().Info(L.T("app.engine_dead_title"),
        L.T("incognito.engine_dead_text"));
}

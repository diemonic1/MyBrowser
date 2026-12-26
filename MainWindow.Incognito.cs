using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

// Окна инкогнито (docs/ARCHITECTURE.md, п. 69). Такое окно — дополнительное, но не профиля: страницы открывает сессия инкогнито
// (IncognitoSession), смена профиля его не закрывает, оно не запоминается и само ничего не запоминает. Закладки и приложения в нём — открытого
// профиля. Программа сама в него ничего не открывает: Focused и Regular его не видят.
public sealed partial class MainWindow
{
    /// <summary>Заголовок всех окон инкогнито: на панели задач и в Alt+Tab — ни сайта, ни программы.</summary>
    internal const string IncognitoTitle = "Инкогнито";

    /// <summary>Владелец страниц окна инкогнито; null — окно обычное. Меняется только после падения движка.</summary>
    private TabContext? _incognito;
    internal bool IsIncognito => _incognito != null;

    /// <summary>Окна профиля — все, кроме инкогнито.</summary>
    private static IEnumerable<MainWindow> Regular => All.Where(w => !w.IsIncognito);

    /// <summary>Ни одного обычного окна не видно (все в трее).</summary>
    private static bool RegularHidden => Regular.All(w => w._closed || !w.AppWindow.IsVisible);

    /// <summary>Окно, с которым сейчас работают, — любое, и инкогнито. Для вопросов программы и места нового окна; открывать в нём — нельзя.</summary>
    internal static MainWindow? FocusedAny => _lastActive is { _closed: false } w && w.AppWindow.IsVisible ? w : Focused;

    /// <summary>Окно для страниц этого владельца, когда своего окна у них нет: у инкогнито — окно инкогнито, у остальных — обычное.</summary>
    private static MainWindow? HostFor(TabContext context)
    {
        if (context.Kind != PageOwnerKind.Incognito) return Focused;
        return FocusedAny is { IsIncognito: true } w ? w : All.LastOrDefault(x => x.IsIncognito && !x._closed) ?? Focused;
    }

    private static void OpenIncognito(MainWindow? from) => OpenWindow(from, incognito: true);

    /// <summary>Профиль выбрали в меню или сочетанием. Окно инкогнито остаётся как есть, поэтому выбранный профиль показывается в обычном.</summary>
    private static async Task ChooseProfileAsync(ProfileInfo p, bool fromIncognito)
    {
        try
        {
            await App.SwitchProfileAsync(p);
            if (fromIncognito && Session.Profile == p && !App.IsExiting) Focused?.BringToFront();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── смена профиля ─────────────────────────────

    /// <summary>
    /// Профиль закрыли или открыли: в окнах инкогнито меняется только то, что было его, — закладки, приложения, табло. Без ожиданий: закрытие и
    /// открытие укладываются в один кадр.
    /// </summary>
    internal static void ProfileChangedInIncognito()
    {
        var windows = All.Where(w => w.IsIncognito && !w._closed).ToList();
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
        if (!opened) _dialogs?.Dismiss(); // в окне-вопросе может быть закладка закрытого профиля
        _sites = opened ? Apps.All : [];
        RebuildSidebar();
        RenderBookmarks(force: true);
        UpdateStar();
        if (!opened) return;
        var loaded = _startLoadedAt;
        OpenFrame(); // обои табло — тоже профиля
        _startLoadedAt = loaded;
        QueueTint();
    }

    // ───────────────────────────── закрытие ─────────────────────────────

    /// <summary>Окно закрыто. Последнее — загрузки отменяются, пока их страницы живы: иначе движок бросил бы недокачанные файлы как есть.</summary>
    private void CancelIncognitoDownloads()
    {
        if (_incognito is { } context && IncognitoSession.IsLast(context)) context.Downloads.Reload(null);
    }

    private void LeaveIncognito()
    {
        if (_incognito is { } context) IncognitoSession.Leave(context);
    }

    private static bool _asking;

    /// <summary>Закрывают последнее окно инкогнито, а загрузка не закончена: true — окно пока остаётся, вопрос задан.</summary>
    private bool AsksBeforeClose()
    {
        if (App.IsExiting || _incognito is not { } context || !IncognitoSession.IsLast(context) || !IncognitoSession.HasDownloads) return false;
        Ask(this, () => { if (!_closed) Close(); });
        return true;
    }

    /// <summary>«Выйти из программы» в меню и в трее: незаконченная загрузка инкогнито пропала бы без следа — список её не помнит.</summary>
    private void AskAndExit()
    {
        if (IncognitoSession.HasDownloads && IncognitoSession.Current is { } context) Ask(HostFor(context) ?? this, App.ExitApp);
        else App.ExitApp();
    }

    private static async void Ask(MainWindow window, Action close)
    {
        if (_asking) return;
        _asking = true;
        try
        {
            window.RevealForDialog();
            var answer = await window._dialogs.Ask("Загрузка не закончена",
                "Когда закроется последнее окно инкогнито, загрузка прервётся. Продолжить её потом не получится.", 420, "Оставить открытым", "Прервать и закрыть");
            if (answer == 1) close();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _asking = false; }
    }

    /// <summary>Выход из программы: закрыть окна инкогнито и немного подождать, пока их папка удалится.</summary>
    internal static async Task EndIncognitoAsync()
    {
        foreach (var w in All.Where(w => w.IsIncognito && !w._closed).ToList())
            try { w.Close(); }
            catch (Exception ex) { Journal.Log(ex); }
        await IncognitoSession.EndedAsync(TimeSpan.FromSeconds(5));
    }

    // ───────────────────────────── падение движка ─────────────────────────────

    /// <summary>Движок инкогнито упал: окна переходят в новую сессию, их вкладки открываются в ней заново.</summary>
    internal static void MoveIncognito(TabContext dead, TabContext next)
    {
        foreach (var w in All.Where(w => w._incognito == dead).ToList())
            try { w.MoveToSession(next); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    private void MoveToSession(TabContext next)
    {
        if (_closed) { _incognito = next; return; }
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
        _incognito = next;
        WatchDownloads();
        UpdateDownloadsButton();
        var fresh = CreateHome();
        OpenFrame();
        RestoreTabs(tabs, active);
        _ = StartHomeAsync(fresh);
    }

    internal static void SayIncognitoBroken(TabContext context) => _ = HostFor(context)?._dialogs.Info("Браузерный движок не работает",
        "В режиме инкогнито он несколько раз подряд завершился с ошибкой. Закройте окна инкогнито и откройте снова.");
}

using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Держит заготовку инкогнито открытого профиля свежей (<see cref="IncognitoTemplate"/>): в фоне, без окон и без единого сайта ставит в неё
/// разрешённые расширения, когда их набор, их копии или сам движок поменялись, и готовит запасную копию вместо забранной. Движок для этого
/// запускается ненадолго и только когда есть что менять. Все вызовы — из потока интерфейса.
/// </summary>
internal static class IncognitoTemplates
{
    /// <summary>Сколько расширения работают после установки: первый запуск (списки, правила) должен остаться в заготовке, а не повторяться каждую сессию.</summary>
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(15);

    private static int _planned;
    private static bool _working, _again;

    /// <summary>Сверить заготовку через <paramref name="delay"/>. Новый вызов отменяет ещё не начатый прежний.</summary>
    public static async void Later(TimeSpan delay)
    {
        var plan = ++_planned;
        await Task.Delay(delay);
        if (plan != _planned) return;
        if (_working) { _again = true; return; }
        _working = true;
        try { await UpdateAsync(); }
        catch (OperationCanceledException) { /* профиль закрыли или программа выходит */ }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _working = false; }
        if (!_again) return;
        _again = false;
        Later(TimeSpan.FromSeconds(5));
    }

    /// <summary>Профиль может держать заготовку: он есть и без пароля.</summary>
    private static bool Allowed(ProfileInfo p) => !p.HasPassword && Session.Config.Profiles.ToArray().Contains(p);

    private static async Task UpdateAsync()
    {
        // Профиля сейчас нет — сверка будет, когда он откроется; отключённые переключателем расширения могут вернуться, заготовка пусть лежит.
        if (App.IsExiting || App.IsSwitching || Session.Profile is not { HasPassword: false } p || Session.Data.ExtensionsPaused) return;
        var wanted = IncognitoExtensions.Wanted(Session.Data, IncognitoSession.Forbids, id => ExtensionLibrary.Find(id)?.Folder);
        if (wanted.Count == 0)
        {
            await Task.Run(() => IncognitoTemplate.Remove(p.Id));
            return;
        }
        var engine = await Task.Run(() => CoreWebView2Environment.GetAvailableBrowserVersionString());
        var now = await Task.Run(() => IncognitoTemplate.Read(p.Id));
        if (now?.Matches(wanted, engine) != true)
        {
            // Инкогнито открыто — человеку сейчас не до второй установки тех же расширений: сверка повторится, когда закроет.
            if (IncognitoSession.IsUsed || App.IsExiting) return;
            await BuildAsync(p, wanted, engine);
        }
        if (App.IsExiting) return;
        var folder = IncognitoSession.NewFolder();
        var placed = false;
        try { placed = await Task.Run(() => IncognitoTemplate.Refill(p.Id, folder, () => Allowed(p))); }
        finally { if (!placed) await RemoveAsync(folder); }
    }

    private static Task RemoveAsync(string folder) => Task.Run(() => IncognitoFolders.Remove(folder, TimeSpan.FromSeconds(10)));

    /// <summary>Новая заготовка: из прежней, если в ней нет лишнего (ставится только разница), иначе с пустой папки.</summary>
    private static async Task BuildAsync(ProfileInfo p, Dictionary<string, string> wanted, string version)
    {
        var folder = IncognitoSession.NewFolder();
        var published = false;
        try
        {
            var states = new Dictionary<string, ExtensionProfileState>();
            await Task.Run(() =>
            {
                IncognitoFolders.Create(folder, IncognitoStorage.TempFolder);
                foreach (var (id, copy) in IncognitoTemplate.Take(p.Id, folder, wanted.Keys, useSpare: false)?.Extensions ?? []) states[id] = new() { Enabled = true, Folder = copy };
            });
            foreach (var id in wanted.Keys) states.TryAdd(id, new() { Enabled = true });
            var engine = EngineHosts.Open(folder, isPrivate: true, incognito: IncognitoStorage.TempFolder);
            var bridge = new ExtensionBridge();
            ExtensionRuntime? runtime = null;
            try
            {
                var env = await engine.Env;
                runtime = new ExtensionRuntime(await engine.TrackAsync(() => bridge.StartAsync(env)), new NoWindows(), states, () => { }, incognito: true);
                await runtime.StartAsync();
                await Task.Delay(FirstRun);
            }
            finally
            {
                runtime?.Dispose();
                bridge.Shutdown();
                engine.Release();
            }
            await engine.ExitedAsync(30);
            // Пока ставили, расширение обновили — копии другие: следующая сверка поправит. Не загрузилось — сессия попробует сама и скажет в журнале.
            var contents = new IncognitoTemplate.Contents(wanted.ToDictionary(x => x.Key, x => states[x.Key].Folder ?? x.Value), version);
            published = await Task.Run(() => DataTransfer.WaitForBrowserExit(Path.Combine(folder, "EBWebView", "lockfile"), TimeSpan.FromSeconds(10))
                && IncognitoTemplate.Publish(folder, p.Id, contents, () => Allowed(p)));
        }
        finally { if (!published) await RemoveAsync(folder); }
    }

    /// <summary>Заготовка собирается без окон: ни вкладок, ни страниц («Спасибо, что поставили») расширениям не открывается.</summary>
    private sealed class NoWindows : IExtensionUi
    {
        private static InvalidOperationException No() => new("Tabs cannot be created right now.");

        public ExtensionTabsState BuildState(int bridgeWindow) => new() { Incognito = true };
        public Task<int> CreateTabAsync(string url, bool active, int? vw) => throw No();
        public Task<int> CreateWindowAsync(IReadOnlyList<string> urls, string type, int? width, int? height, int? left, int? top, bool focused) => throw No();
        public void CloseTabs(IReadOnlyList<int> windows) { }
        public void ActivateTab(int window) { }
        public void CloseWindow(int vw) { }
        public void FocusWindow(int? vw) { }
        public void OpenPopup(string extId, int? callerWindow) => throw No();
        public void OpenOptions(string extId) => throw No();
        public void OpenSidePanel(string extId, string url) => throw No();
        public Task<string> CaptureAsync(string format, int? quality) => throw No();
        public Task<string?> ChooseSavePathAsync(string suggestedName) => Task.FromResult<string?>(null);
        public void DownloadFinished(string extId, string path) { }
        public void ShowNotification(string extId, string id, string title, string message, string? iconDataUrl, IReadOnlyList<string> buttons,
            Action click, Action<int> button, Action closed) { }
        public void CloseNotification(string extId, string id) { }
        public void ActionChanged(string extId) { }
        public BookmarkStore Bookmarks => throw No();
        public void BookmarkCreated(string url) { }
    }
}

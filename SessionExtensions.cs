using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Расширения одной сессии инкогнито: свой мост и своя среда в её движке, отдельно от расширений профиля. Работают включённые и разрешённые
/// в открытом профиле (<see cref="IncognitoExtensions"/>); их данные — копия данных профиля, обратно ничего не пишется. Есть, только когда
/// сессия идёт во временной папке: приватный режим WebView2 расширения не запускает. Устанавливать их почти никогда не нужно: они уже стоят в
/// копии заготовки (<see cref="IncognitoTemplate"/>), здесь ставится только разница. Все вызовы — из потока интерфейса.
/// </summary>
/// <param name="prepared">Что уже стоит в папке сессии (<see cref="PrepareAsync"/>).</param>
internal sealed class SessionExtensions(TabContext owner, Task<SessionExtensions.Ready?> prepared)
{
    /// <summary>Дольше страница расширений не ждёт.</summary>
    private static readonly TimeSpan PageWait = TimeSpan.FromSeconds(3);

    private readonly Dictionary<string, ExtensionProfileState> _states = new();
    private readonly TaskCompletionSource _ready = new();
    private ExtensionBridge? _bridge;
    /// <summary>Профиль, чьи разрешения и данные сейчас в сессии.</summary>
    private string? _from;
    private bool _stopped;
    /// <summary>Сверки идут по одной, каждая — с тем, что в профиле сейчас.</summary>
    private Task _work = Task.CompletedTask;

    /// <summary>null — ещё запускаются или сессия кончилась.</summary>
    public ExtensionRuntime? Runtime { get; private set; }

    /// <summary>Папка сессии готова или готовить её уже нечем: движок можно запускать, а папку закрытой сессии — удалять. Ошибкой не кончается.</summary>
    public Task Prepared => prepared;

    /// <param name="Profile">Из чьей заготовки.</param>
    internal sealed record Ready(string Profile, IncognitoTemplate.Contents Contents);

    /// <summary>
    /// Кладёт в новую папку сессии заготовку открытого профиля и свежие данные его расширений — пока движок не запущен. null — заготовки
    /// нет (профиль с паролем, её ещё не сделали, в ней расширение, у которого сняли галочку): расширения поставятся в этой сессии с нуля.
    /// </summary>
    public static Task<Ready?> PrepareAsync(string folder)
    {
        if (TabContext.Open is not { IsOpenProfile: true, Profile: { HasPassword: false } p } profile) return Task.FromResult<Ready?>(null);
        var allowed = IncognitoExtensions.Wanted(Session.Data, IncognitoSession.Forbids, id => ExtensionLibrary.Find(id)?.Folder).Keys.ToList();
        var from = Path.Combine(profile.Engine.Folder, "EBWebView", "WV2Profile_main");
        return Task.Run(() =>
        {
            try
            {
                var contents = IncognitoTemplate.Take(p.Id, folder, allowed);
                OpenTrace.Step(contents != null ? "инкогнито: заготовка взята" : "инкогнито: заготовки нет");
                if (contents == null) return null;
                var to = Path.Combine(folder, "EBWebView", "WV2Profile_main");
                Parallel.ForEach(allowed.Where(id => contents.Extensions.ContainsKey(id) && ExtensionImport.HasData(from, id)), id => ExtensionImport.CopyData(from, id, to));
                OpenTrace.Step("инкогнито: данные расширений скопированы");
                return new Ready(p.Id, contents);
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                return null;
            }
        });
    }

    public void Start() => _work = StartAsync();

    /// <summary>Первой странице — дождаться расширений: иначе блокировщик её пропустил бы.</summary>
    public Task ReadyAsync() => _ready.Task.IsCompleted ? Task.CompletedTask : Task.WhenAny(_ready.Task, Task.Delay(PageWait));

    /// <summary>В профиле что-то поменялось: галочки, набор расширений или сам профиль. Ждать нужно, только если дальше удаляются папки расширений.</summary>
    public Task RefreshAsync()
    {
        if (_stopped) return Task.CompletedTask;
        // Профиль уже другой: идущая сверка расширения прежнего не поставит (ExtensionRuntime.SyncAsync смотрит состояние перед самой установкой).
        if (_from != null && _from != Session.Profile?.Id) IncognitoExtensions.Apply(_states, null, IncognitoSession.Forbids);
        return _work = NextAsync(_work);
    }

    /// <summary>Сессия кончается; страницы расширений уже закрыты.</summary>
    public void Stop()
    {
        _stopped = true;
        Runtime?.Dispose();
        Runtime = null;
        _bridge?.Shutdown();
        _bridge = null;
        _ready.TrySetResult();
    }

    private async Task StartAsync()
    {
        try
        {
            var env = await owner.Engine.Env;
            if (_stopped) return;
            if (await prepared is { } ready)
            {
                _from = ready.Profile; // профиль успели сменить — первая же сверка уберёт эти расширения вместе с данными
                foreach (var (id, copy) in ready.Contents.Extensions) _states[id] = new() { Enabled = true, Folder = copy };
            }
            var bridge = _bridge = new ExtensionBridge();
            var cw = await owner.Engine.TrackAsync(() => bridge.StartAsync(env));
            if (_stopped) return; // мост закрыл Stop
            Runtime = new ExtensionRuntime(cw, MainWindow.ExtensionUiFor(owner), _states, () => { }, incognito: true) { BeforeInstall = CopyDataAsync };
            await SyncAsync(Runtime.StartAsync);
            OpenTrace.Step($"инкогнито: расширения готовы, поставлено заново — {Runtime?.InstalledNow ?? 0}");
            IncognitoTemplates.Later(TimeSpan.FromSeconds(10)); // запасная копия вместо взятой: снова открыть инкогнито можно будет так же быстро
            if (!_stopped) MainWindow.RunWaitingClick();
        }
        catch (OperationCanceledException) { /* сессию закрыли раньше, чем подготовился движок */ }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _ready.TrySetResult(); }
    }

    private async Task NextAsync(Task previous)
    {
        await previous;
        try { if (!_stopped && Runtime is { } rt) await SyncAsync(rt.SyncAsync); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async Task SyncAsync(Func<Task> sync)
    {
        if (_from != null && _from != Session.Profile?.Id)
        {
            // Сначала убрать всё прежнего профиля вместе с данными: у нового те же расширения начнут со своих.
            IncognitoExtensions.Apply(_states, null, IncognitoSession.Forbids);
            _from = null;
            await sync();
            if (_stopped) return;
        }
        var data = Session.Profile != null ? Session.Data : null;
        _from = Session.Profile?.Id;
        IncognitoExtensions.Apply(_states, data, IncognitoSession.Forbids);
        if (Runtime is not { } rt) return;
        rt.Paused = data?.ExtensionsPaused == true;
        await sync();
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Данные расширения из открытого профиля. Не скопировались — оно начнёт с пустых.</summary>
    private async Task CopyDataAsync(string id)
    {
        try
        {
            var to = Path.Combine(owner.Engine.Folder, "EBWebView", "WV2Profile_main");
            await Task.Run(() => ExtensionImport.DropData(to, id)); // остатки прежней установки
            var profile = TabContext.Open;
            if (!profile.IsOpenProfile || profile.Profile is not { } p || p.Id != _from) return;
            await Task.WhenAny(profile.Engine.Env, Task.Delay(TimeSpan.FromSeconds(20))); // профиль с паролем ещё распаковывается
            if (_stopped || !profile.Engine.Env.IsCompletedSuccessfully || !profile.IsOpenProfile) return;
            var from = Path.Combine(profile.Engine.Folder, "EBWebView", "WV2Profile_main");
            // Windows без шифрования файлов: данные профиля с паролем открытыми на диск не ложатся.
            if (p.HasPassword && !File.GetAttributes(to).HasFlag(FileAttributes.Encrypted)) return;
            await Task.Run(() => ExtensionImport.CopyData(from, id, to));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}

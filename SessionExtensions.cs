using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Расширения одной сессии инкогнито: свой мост и своя среда в её движке, отдельно от расширений профиля. Работают включённые и разрешённые
/// в открытом профиле (<see cref="IncognitoExtensions"/>); их данные — копия данных профиля, обратно ничего не пишется. Есть, только когда
/// сессия идёт во временной папке: приватный режим WebView2 расширения не запускает. Все вызовы — из потока интерфейса.
/// </summary>
internal sealed class SessionExtensions(TabContext owner)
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
            var bridge = _bridge = new ExtensionBridge();
            var cw = await owner.Engine.TrackAsync(() => bridge.StartAsync(env));
            if (_stopped) return; // мост закрыл Stop
            Runtime = new ExtensionRuntime(cw, MainWindow.ExtensionUiFor(owner), _states, () => { }, incognito: true) { BeforeInstall = CopyDataAsync };
            await SyncAsync(Runtime.StartAsync);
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

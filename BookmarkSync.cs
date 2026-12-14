using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;

namespace MyBrowser;

/// <summary>
/// Синхронизация закладок с другим браузером (Chrome, Яндекс и любой на Chromium) через его расширение
/// «D!EMONIC | MyBrowser Sync» (репозиторий BrowserExtensions, папка DIEMONIC_MyBrowserSync).
/// <para>
/// Связь — WebSocket на 127.0.0.1 (первый свободный из <see cref="Ports"/>): расширение само находит запущенный
/// MyBrowser, никаких записей в реестре и вспомогательных программ. Пускаем только расширения
/// (заголовок Origin «chrome-extension://…» — сайт его подделать не может).
/// </para>
/// <para>
/// Синхронизация своя у каждого профиля и только с одним браузером: файл <see cref="ConfigFile"/> в файлах профиля
/// (у профиля с паролем — зашифрован). Первое подключение расширения — вопрос «включить?»; дальше без вопросов.
/// Сверку деревьев делает <see cref="BookmarkSyncMerge"/>, расширение только отдаёт дерево и выполняет правки.
/// Пока синхронизация включена, импорт закладок недоступен (<see cref="IsEnabled"/>).
/// </para>
/// </summary>
public static class BookmarkSync
{
    public static readonly int[] Ports = [51827, 51828, 51829];
    private const string ConfigFile = "bookmark-sync.json";
    private const int MaxMessage = 64 * 1024 * 1024;

    public sealed class Config
    {
        public bool Enabled { get; set; }
        public string? InstallId { get; set; }
        public string? Browser { get; set; }
        public DateTime? LastSyncUtc { get; set; }
        public SyncBase? Base { get; set; }
    }

    private sealed class Client
    {
        public required WebSocket Socket { get; init; }
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public string? InstallId;
        public string Browser = "";
        public string State = "";
        /// <summary>Идёт сверка: ждём дерево или подтверждение правок.</summary>
        public bool Busy;
        /// <summary>Пока шла сверка, что-то поменялось — сверить ещё раз.</summary>
        public bool Dirty;
        public DateTime BusySince;
        public int Seq;
        public SyncMergeResult? Pending;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions FileJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static BookmarkStore? _store;
    private static Func<Window?> _owner = () => null;
    private static Func<string?> _profileName = () => null;
    private static ProfileFiles? _files;
    private static bool _filesKnown;
    private static Config _config = new();
    private static readonly List<Client> _clients = new();
    /// <summary>Расширения, которым в этот запуск ответили «Отмена» (или от которых синхронизацию отключили) — не спрашивать снова сами.</summary>
    private static readonly HashSet<string> _declined = new();
    private static bool _asking;
    private static bool _applyingLocal;
    private static readonly System.Windows.Threading.DispatcherTimer _localTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private static TcpListener? _listener;

    /// <summary>Поменялось то, что видно в настройках (включили, отключили, подключилось расширение).</summary>
    public static event Action? StatusChanged;

    /// <summary>Синхронизация включена в открытом профиле — импорт закладок недоступен.</summary>
    public static bool IsEnabled => _files != null && _config.Enabled;
    /// <summary>С каким браузером синхронизируется открытый профиль.</summary>
    public static string? Browser => IsEnabled ? _config.Browser : null;
    public static DateTime? LastSyncUtc => IsEnabled ? _config.LastSyncUtc : null;
    /// <summary>Расширение браузера, с которым включена синхронизация, сейчас подключено.</summary>
    public static bool Connected => IsEnabled && _clients.Any(c => c.InstallId == _config.InstallId);
    /// <summary>Подключённые расширения, с которыми синхронизация не включена (их можно включить из настроек).</summary>
    public static IReadOnlyList<(string InstallId, string Browser)> Waiting =>
        _clients.Where(c => c.InstallId != null && !(IsEnabled && c.InstallId == _config.InstallId))
            .Select(c => (c.InstallId!, c.Browser)).DistinctBy(c => c.Item1).ToList();

    /// <summary>Запускается главным окном один раз.</summary>
    public static void Start(BookmarkStore store, Func<Window?> owner, Func<string?> profileName)
    {
        if (_store != null) return;
        _store = store;
        _owner = owner;
        _profileName = profileName;
        _localTimer.Tick += (_, _) =>
        {
            _localTimer.Stop();
            if (Active() is { } c) RequestTree(c);
        };
        store.Changed += OnStoreChanged;
        OnStoreChanged();
        Listen();
    }

    /// <summary>Выход из программы: закрыть подключения (расширения сами переподключатся при следующем запуске).</summary>
    public static void Stop()
    {
        try { _listener?.Stop(); } catch { /* уже остановлен */ }
        foreach (var c in _clients.ToList())
            try { c.Socket.Abort(); } catch { /* уже закрыт */ }
    }

    // ───────────────────────────── включение и отключение ─────────────────────────────

    public static void Enable(string installId)
    {
        var client = _clients.FirstOrDefault(c => c.InstallId == installId);
        if (client == null || _files == null) return;
        _config = new Config { Enabled = true, InstallId = installId, Browser = client.Browser };
        _declined.Remove(installId);
        SaveConfig();
        foreach (var c in _clients) Evaluate(c);
        StatusChanged?.Invoke();
    }

    public static void Disable()
    {
        if (_files == null) return;
        _config = new Config();
        SaveConfig();
        foreach (var c in _clients)
        {
            if (c.InstallId != null) _declined.Add(c.InstallId);
            c.Busy = false;
            c.Dirty = false;
            c.Pending = null;
            Evaluate(c);
        }
        StatusChanged?.Invoke();
    }

    // ───────────────────────────── профиль и наши правки ─────────────────────────────

    private static void OnStoreChanged()
    {
        if (_store == null || _applyingLocal) return;
        if (!_filesKnown || !ReferenceEquals(_store.Files, _files))
        {
            // Открыли другой профиль (или закрыли текущий): у него своя синхронизация.
            _filesKnown = true;
            _files = _store.Files;
            _config = LoadConfig();
            foreach (var c in _clients)
            {
                c.Busy = false;
                c.Dirty = false;
                c.Pending = null;
                Evaluate(c);
            }
            StatusChanged?.Invoke();
            return;
        }
        if (Active() != null)
        {
            _localTimer.Stop();
            _localTimer.Start();
        }
    }

    private static Config LoadConfig()
    {
        if (_files == null) return new Config();
        try { return _files.ReadJson<Config>(ConfigFile, FileJson) ?? new Config(); }
        catch (Exception ex) { App.Log(ex); return new Config(); }
    }

    private static void SaveConfig()
    {
        try { _files?.WriteText(ConfigFile, JsonSerializer.Serialize(_config, FileJson)); }
        catch (Exception ex) { App.Log(ex); }
    }

    private static Client? Active() =>
        IsEnabled ? _clients.FirstOrDefault(c => c.InstallId == _config.InstallId) : null;

    // ───────────────────────────── состояние расширения ─────────────────────────────

    /// <summary>Что сказать расширению: active / busy / off / asking / noprofile — и спросить, если оно новое.</summary>
    private static void Evaluate(Client c)
    {
        if (c.InstallId == null) return;
        if (_files == null) { SendStatus(c, "noprofile"); return; }
        if (_config.Enabled)
        {
            if (c.InstallId == _config.InstallId)
            {
                if (_config.Browser != c.Browser && c.Browser.Length > 0) { _config.Browser = c.Browser; SaveConfig(); }
                SendStatus(c, "active");
                RequestTree(c);
            }
            else SendStatus(c, "busy");
            return;
        }
        if (_declined.Contains(c.InstallId)) { SendStatus(c, "off"); return; }
        Ask(c);
    }

    private static void SendStatus(Client c, string state)
    {
        c.State = state;
        Send(c, new { type = "status", state, profile = _profileName() ?? "", browser = _config.Browser ?? "" });
    }

    private static void Ask(Client c)
    {
        SendStatus(c, "asking");
        if (_asking) return;
        _asking = true;
        var installId = c.InstallId!;
        // Не изнутри обработчика сообщения: окно-вопрос ждёт ответа, а сообщения пусть идут своим чередом.
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var client = _clients.FirstOrDefault(x => x.InstallId == installId);
                if (client == null || _files == null || _config.Enabled) return;
                var profile = _profileName();
                var yes = Dialogs.Confirm(_owner(), $"Синхронизировать закладки с «{client.Browser}»?",
                    $"В «{client.Browser}» установлено расширение MyBrowser Sync. Если включить, закладки " +
                    (string.IsNullOrEmpty(profile) ? "этого профиля" : $"профиля «{profile}»") +
                    " и этого браузера объединятся (одинаковые не удвоятся) и дальше будут меняться вместе: " +
                    "добавили, переименовали, перенесли или удалили здесь — то же произойдёт там, и наоборот. " +
                    "Его «Другие закладки» — папка «Другие закладки» на нашей панели.\n\n" +
                    "Пока синхронизация включена, импорт закладок недоступен. Отключить — в настройках, раздел «Закладки».",
                    "Включить");
                if (yes && _clients.Any(x => x.InstallId == installId)) Enable(installId);
                else
                {
                    _declined.Add(installId);
                    foreach (var x in _clients.Where(x => x.InstallId == installId)) Evaluate(x);
                    StatusChanged?.Invoke();
                }
            }
            finally
            {
                _asking = false;
                // Пока висел вопрос, могли подключиться другие — спросить и их.
                foreach (var x in _clients.Where(x => x.State == "asking").ToList()) Evaluate(x);
            }
        });
    }

    // ───────────────────────────── сверка ─────────────────────────────

    private static void RequestTree(Client c)
    {
        // Ответа нет полминуты (расширение не смогло прочитать закладки, потерялось сообщение) — спросить заново.
        if (c.Busy && DateTime.UtcNow - c.BusySince < TimeSpan.FromSeconds(30)) { c.Dirty = true; return; }
        c.Busy = true;
        c.Pending = null;
        c.BusySince = DateTime.UtcNow;
        Send(c, new { type = "getTree", seq = ++c.Seq });
    }

    private static void OnTree(Client c, SyncRemoteTree? tree)
    {
        if (_store == null || Active() != c) return;
        if (c.Pending != null) { c.Dirty = true; return; } // ждём подтверждения прошлых правок
        if (tree?.Bar == null) { c.Busy = false; return; }
        c.Busy = true;
        c.BusySince = DateTime.UtcNow;
        SyncMergeResult result;
        try { result = BookmarkSyncMerge.Merge(_store.Bar, tree, _config.Base); }
        catch (Exception ex)
        {
            App.Log(ex);
            c.Busy = false;
            return;
        }
        if (result.LocalChanged)
        {
            _applyingLocal = true;
            try { _store.Replace(result.Bar); }
            finally { _applyingLocal = false; }
        }
        if (result.Ops.Count == 0)
        {
            Finish(c, result.Base, new Dictionary<string, string>());
            return;
        }
        c.Pending = result;
        Send(c, new { type = "apply", seq = c.Seq, ops = result.Ops });
    }

    private static void OnApplied(Client c, JsonNode msg)
    {
        if (Active() != c || c.Pending is not { } pending) return;
        var created = new Dictionary<string, string>();
        if (msg["created"] is JsonObject obj)
            foreach (var (k, v) in obj)
                if (v?.GetValue<string>() is { } id) created[k] = id;
        if (msg["failed"] is JsonArray failed && failed.Count > 0)
            App.Log(new InvalidOperationException("Синхронизация закладок: браузер не принял правки: " + failed.ToJsonString()));
        c.Pending = null;
        Finish(c, pending.Base, created);
    }

    private static void Finish(Client c, SyncBase newBase, Dictionary<string, string> created)
    {
        BookmarkSyncMerge.Resolve(newBase, created);
        _config.Base = newBase;
        _config.LastSyncUtc = DateTime.UtcNow;
        SaveConfig();
        c.Busy = false;
        if (c.Dirty)
        {
            c.Dirty = false;
            RequestTree(c);
        }
        StatusChanged?.Invoke();
    }

    // ───────────────────────────── сообщения ─────────────────────────────

    private static void OnMessage(Client c, string text)
    {
        JsonNode? msg;
        try { msg = JsonNode.Parse(text); }
        catch { return; }
        if (msg == null) return;
        switch (msg["type"]?.GetValue<string>())
        {
            case "hello":
                c.InstallId = msg["installId"]?.GetValue<string>() is { Length: > 0 and <= 100 } id ? id : null;
                c.Browser = BrowserTitle(msg["browser"]?.GetValue<string>());
                Evaluate(c);
                StatusChanged?.Invoke();
                break;
            case "ping":
                Send(c, new { type = "pong" });
                break;
            case "tree":
                SyncRemoteTree? tree = null;
                try { tree = msg["tree"]?.Deserialize<SyncRemoteTree>(Json); }
                catch (Exception ex) { App.Log(ex); }
                OnTree(c, tree);
                break;
            case "applied":
                OnApplied(c, msg);
                break;
            case "request":
                if (c.InstallId == null || IsEnabled) { Evaluate(c); break; }
                _declined.Remove(c.InstallId);
                Ask(c);
                break;
            case "syncNow":
                if (Active() == c) RequestTree(c);
                else Evaluate(c);
                break;
        }
    }

    private static string BrowserTitle(string? name) => name switch
    {
        "Yandex Browser" => "Яндекс Браузер",
        null or "" => "Браузер",
        _ => name.Length > 60 ? name[..60] : name,
    };

    private static void Send(Client c, object msg)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        _ = Task.Run(async () =>
        {
            await c.SendLock.WaitAsync();
            try
            {
                if (c.Socket.State == WebSocketState.Open)
                    await c.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { /* отключились — уберёт цикл чтения */ }
            finally { c.SendLock.Release(); }
        });
    }

    // ───────────────────────────── WebSocket-сервер ─────────────────────────────

    private static void Listen()
    {
        foreach (var port in Ports)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start();
                _listener = listener;
                _ = Task.Run(() => AcceptLoop(listener));
                return;
            }
            catch (SocketException) { /* порт занят — следующий */ }
        }
        App.Log(new InvalidOperationException("Синхронизация закладок: все порты заняты: " + string.Join(", ", Ports)));
    }

    private static async Task AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(); }
            catch { return; } // остановлен
            _ = Task.Run(() => Serve(tcp));
        }
    }

    private static async Task Serve(TcpClient tcp)
    {
        using var _ = tcp;
        var stream = tcp.GetStream();
        WebSocket socket;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var head = await ReadHead(stream, cts.Token);
            var lines = head.Split("\r\n");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            var origin = headers.GetValueOrDefault("Origin") ?? "";
            if (!lines[0].StartsWith("GET /mybrowser-sync", StringComparison.Ordinal)
                || !origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                || headers.GetValueOrDefault("Sec-WebSocket-Key") is not { Length: > 0 } key)
            {
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                return;
            }
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
            socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(30),
            });
        }
        catch { return; }

        var client = new Client { Socket = socket };
        var dispatcher = Application.Current.Dispatcher;
        await dispatcher.InvokeAsync(() => _clients.Add(client));
        try
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var r = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (message.Length > MaxMessage) break;
                if (!r.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                await dispatcher.InvokeAsync(() =>
                {
                    try { OnMessage(client, text); }
                    catch (Exception ex) { App.Log(ex); }
                });
            }
        }
        catch { /* соединение оборвалось */ }
        finally
        {
            try { socket.Abort(); } catch { /* уже закрыт */ }
            await dispatcher.InvokeAsync(() =>
            {
                _clients.Remove(client);
                StatusChanged?.Invoke();
            });
        }
    }

    private static async Task<string> ReadHead(NetworkStream stream, CancellationToken ct)
    {
        // По байту до пустой строки: сразу за заголовками пойдут кадры WebSocket, их не трогаем.
        var bytes = new List<byte>(1024);
        var one = new byte[1];
        while (bytes.Count < 16 * 1024)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new IOException("closed");
            bytes.Add(one[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray(), 0, n - 4);
        }
        throw new IOException("header too large");
    }
}

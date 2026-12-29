using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>Что синхронизации нужно от программы. «В потоке интерфейса» — внутри <see cref="Ui{T}"/>.</summary>
public interface ISyncHost
{
    /// <summary>Папка для состояния синхронизации (не профиля).</summary>
    string StateDir { get; }
    Task<T> Ui<T>(Func<T> f);

    /// <summary>Общее: настройки, список профилей, расширения. blobs — содержимое файлов, на которые ссылаются записи.</summary>
    Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs);
    /// <summary>Применяет общее; возвращает, что применилось (или осознанно не применяется здесь). Остальное предложат снова.</summary>
    Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob);

    /// <summary>В потоке интерфейса.</summary>
    List<ProfileInfo> Profiles();
    /// <summary>В потоке интерфейса: сами данные профиля (открытого — живые); null — сейчас недоступны (закрыт с паролем, идёт смена).</summary>
    SyncProfile? OpenProfile(ProfileInfo p);
    /// <summary>В потоке интерфейса: применённое к данным показать и сохранить.</summary>
    void CommitProfile(ProfileInfo p, SyncProfile data, bool history);
    void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths);
    /// <summary>Дождаться записи данных на диск.</summary>
    Task FlushAsync();
    /// <summary>Закрытый ключ открытого профиля с паролем (копия).</summary>
    byte[]? PrivateKey(string profileId);
    /// <summary>В потоке интерфейса: открытые вкладки профиля; null — профиль закрыт.</summary>
    List<TabState>? Tabs(ProfileInfo p);
    /// <summary>В потоке интерфейса: закрыть вкладки, о которых попросило другое устройство.</summary>
    void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs);
    /// <summary>Пропало много закладок или приложений: true — удалить везде, false — вернуть из облака, null — решить позже.</summary>
    Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count);
    /// <summary>Файлы данных расширений для первого переноса (расширение → архив); меняются редко.</summary>
    Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p);
}

/// <summary>
/// Синхронизация профилей, настроек, закладок, истории и расширений через S3-хранилище.
///
/// Каждое устройство пишет только в свою папку devices/&lt;id&gt; и держит там полную копию общих данных; чужие папки только
/// читает. Поэтому одновременные записи не сталкиваются, а пропажа чужих (или всех) файлов ничего здесь не удаляет.
/// Данные разбиты на записи (SyncItem), у каждой — время изменения; при объединении побеждает более позднее.
/// Файлы устройства: manifest (список версий, пишется последним), c — общее, p-/h-/t-/b-&lt;профиль&gt; — данные, история, вкладки
/// и указатель картинок, k-* — пачки картинок (не меняются), x-* — данные расширений.
/// dry — прикидка размера: ничего не записывает на этом устройстве.
/// Файлы профиля с паролем дополнительно закрыты его ключом: без пароля профиля их не прочитать и с паролем синхронизации.
/// </summary>
public sealed class SyncEngine(ISyncHost host, IObjectStore store, byte[] key, string folder, string device, string deviceName, bool dry = false, RequestStats? requests = null)
{
    /// <summary>Файл к отправке. Quiet — меняется постоянно (история, вкладки): уходит через пять минут и не едет попутно с другими.</summary>
    private sealed record Outgoing(byte[] Data, string? PublicKey, bool Quiet = false)
    {
        /// <summary>Сколько внутри вкладок или просьб — для журнала.</summary>
        public int Items { get; init; }
        /// <summary>То же, что уже лежит в облаке, только под ключом профиля (<see cref="SealOwnAsync"/>): в журнале это не новость.</summary>
        public bool Resealed { get; init; }
        /// <summary>Версия — по исходным данным: под ключом профиля шифр каждый раз другой.</summary>
        public string Rev => SyncCrypto.Hash([.. Data, .. System.Text.Encoding.UTF8.GetBytes(PublicKey ?? "")]);
    }

    private sealed class Published
    {
        /// <summary>Отпечаток ключа: сменили пароль, бакет или папку — всё отправляется заново.</summary>
        public string Key { get; set; } = "";
        public Dictionary<string, string> Files { get; set; } = new();
        /// <summary>Раздел (c или профиль) → отпечаток → место в пачке.</summary>
        public Dictionary<string, Dictionary<string, BlobPlace>> Blobs { get; set; } = new();
        /// <summary>
        /// Файлы профилей с паролем, про которые известно, что в облаке они закрыты ключом профиля: имя → <see cref="SealMark"/>. Чего здесь нет
        /// (прежняя версия не записывала), то проверяется один раз.
        /// </summary>
        public Dictionary<string, string> Sealed { get; set; } = new();
        /// <summary>Когда последний раз отправляли данные расширений профиля.</summary>
        public Dictionary<string, DateTime> ExtensionData { get; set; } = new();
    }

    private sealed class Remote
    {
        public string? ETag;
        public SyncManifest Manifest = new();
        public readonly Dictionary<string, (string Rev, Dictionary<string, BlobPlace> Index)> Blobs = new();
        /// <summary>Вкладки профилей, как прочитаны последний раз.</summary>
        public readonly Dictionary<string, (string Rev, List<TabState> Tabs)> Tabs = new();
        /// <summary>Версии просьб закрыть вкладки, которые уже выполнены.</summary>
        public readonly Dictionary<string, string> Asked = new();
        /// <summary>Призыв этого устройства, на который здесь уже ответили.</summary>
        public string? Answered;
    }

    private static readonly TimeSpan ListEvery = TimeSpan.FromMinutes(15), QuietEvery = TimeSpan.FromMinutes(5), ExtensionDataEvery = TimeSpan.FromDays(1);
    private const int PackSize = 6 * 1024 * 1024;

    private readonly string _root = (folder.Trim('/') is { Length: > 0 } f ? f + "/" : "") + "devices/";
    private readonly Dictionary<string, Remote> _remotes = new();
    private readonly Dictionary<string, byte[]> _packs = new();
    private readonly ConditionalWeakTable<ProfileFiles, ConcurrentDictionary<string, (long Length, DateTime Time, string Hash)>> _hashes = new();
    private Published? _published;
    private DateTime _listed;
    /// <summary>С какого времени история и вкладки ждут отправки.</summary>
    private DateTime? _quietSince;
    private long _sentBytes;

    /// <summary>Закрытые профили, уже сверенные (и с какими версиями чужих файлов): пока в облаке нет нового, второй раз не читаются.</summary>
    private readonly ConcurrentDictionary<string, string> _checked = new();

    /// <summary>Профили, которые здесь не сверяются, и почему (id → текст).</summary>
    public ConcurrentDictionary<string, string> Skipped { get; } = new();
    /// <summary>Сколько байт отправлено за всё время работы программы.</summary>
    public long SentBytes => _sentBytes;
    /// <summary>Призыв к другим устройствам прислать всё сейчас; новое значение уходит с ближайшим проходом. Менять не во время прохода.</summary>
    public string? Call { get; set; }
    private string? _sentCall;
    /// <summary>Есть изменения, отправка которых отложена (история и вкладки).</summary>
    public bool Waiting { get; private set; }
    public IReadOnlyList<(string Name, DateTime Utc)> OtherDevices => _remotes.Values.Select(r => (r.Manifest.Name, r.Manifest.Utc)).ToList();

    /// <summary>Что отправлено и получено за последний проход (для журнала). Не отправленное переходит в следующий.</summary>
    public SyncReport Report { get; private set; } = new();
    /// <summary>Свои правки, которые ещё не ушли: файл → вид → сколько.</summary>
    private readonly Dictionary<string, Dictionary<string, int>> _unsent = new();

    /// <summary>Считает правки, которые нашёл Diff.</summary>
    private void Diff(SyncState state, string file, IReadOnlyDictionary<string, string> local, bool join)
    {
        var before = state.Items.ToDictionary(i => i.Key, i => i.Value.S);
        state.Diff(local, Now, device, join);
        foreach (var (k, it) in state.Items)
            if (!before.TryGetValue(k, out var s) || s != it.S)
            {
                if (!_unsent.TryGetValue(file, out var counts)) _unsent[file] = counts = new();
                SyncReport.Count(counts, SyncReport.KindOf(k));
            }
    }

    /// <summary>Данные закрытого профиля могли измениться — сверить его в следующий раз.</summary>
    public void Recheck(string profileId) => _checked.TryRemove(profileId, out _);

    private string Path(string dev, string name) => _root + dev + "/" + name;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ───────────────────────────── проход ─────────────────────────────

    /// <summary>Один проход: прочитать новое у других, объединить, применить здесь, отправить своё.</summary>
    public async Task RunAsync(bool force = false, CancellationToken ct = default)
    {
        Directory.CreateDirectory(host.StateDir);
        Report = new();
        LoadPublished();
        await ReadManifestsAsync(force, ct);
        var calls = _remotes.Values.Where(r => r.Manifest.Call is { } c && c != r.Answered).Select(r => (Remote: r, r.Manifest.Call)).ToList();
        var output = new Dictionary<string, Outgoing>();
        try
        {
            await SyncCommonAsync(output, ct);
            foreach (var p in await host.Ui(host.Profiles))
            {
                ct.ThrowIfCancellationRequested();
                await SyncProfileAsync(p, output, ct);
                await SealOwnAsync(p.Id, output, ct);
            }
            await PublishAsync(output, force || calls.Count > 0, ct); // зовут — вкладки и история уходят сразу
            WriteLocal("published.json", _published!); // что оказалось уже закрытым; отправка к этому месту закончена
            foreach (var (remote, call) in calls) remote.Answered = call; // только теперь: оборвалось — ответим в следующий раз
            await CleanPacksAsync(ct);
        }
        finally { _packs.Clear(); }
    }

    private Published NewPublished() => new() { Key = SyncCrypto.Hash([.. "published"u8, .. key]) };

    private void LoadPublished()
    {
        if (_published != null) return;
        var fresh = NewPublished();
        _published = ReadLocal<Published>("published.json") is { } p && p.Key == fresh.Key ? p : fresh;
    }

    private List<string> _ownPacks = [];

    /// <summary>Свои пачки картинок, на которые больше ничего не ссылается (сменили пароль, прошлая отправка оборвалась).</summary>
    private async Task CleanPacksAsync(CancellationToken ct)
    {
        if (_ownPacks.Count == 0) return;
        var used = _published!.Blobs.Values.SelectMany(b => b.Values).Select(b => b.Pack).ToHashSet();
        foreach (var name in _ownPacks.Where(n => !used.Contains(n))) await store.DeleteAsync(Path(device, name), ct);
        _ownPacks = [];
    }

    private async Task ReadManifestsAsync(bool force, CancellationToken ct)
    {
        if (force || DateTime.UtcNow - _listed > ListEvery)
        {
            var all = await store.ListAsync(_root, ct);
            _ownPacks = all.Where(k => k.StartsWith(Path(device, "k-"), StringComparison.Ordinal)).Select(k => k[Path(device, "").Length..]).ToList();
            var found = all.Where(k => k.EndsWith("/manifest", StringComparison.Ordinal))
                .Select(k => k[_root.Length..^"/manifest".Length]).ToHashSet();
            // Своих файлов в облаке нет (его очистили, сменили бакет) — отправить всё заново. Здесь ничего не удаляется.
            if (!found.Contains(device) && _published!.Files.Count > 0) _published = NewPublished();
            lock (_remotes) // OtherTabs читает их из потока интерфейса
            {
                foreach (var gone in _remotes.Keys.Where(k => !found.Contains(k)).ToList()) _remotes.Remove(gone);
                foreach (var id in found.Where(k => k != device)) _remotes.TryAdd(id, new Remote());
            }
            _listed = DateTime.UtcNow;
        }
        foreach (var (id, remote) in _remotes)
        {
            var name = Path(id, "manifest");
            var r = await store.GetAsync(name, remote.ETag, ct);
            if (r.NotModified || r.Data == null) continue;
            var manifest = Parse<SyncManifest>(SyncCrypto.Open(key, name, r.Data));
            if (manifest.Format > 1) throw new InvalidDataException(L.T("sync.errors.newer_version", ("device", manifest.Name)));
            remote.Manifest = manifest;
            remote.ETag = r.ETag;
            if (manifest.Requests is { } counts) requests?.Received(id, manifest.Name, counts);
        }
    }

    private static T Parse<T>(byte[] data) => JsonSerializer.Deserialize<T>(data, SyncProfile.Json) ?? throw new InvalidDataException(L.T("sync.errors.empty_file"));
    private static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, SyncProfile.Json);

    private T? ReadLocal<T>(string name) where T : class => new FolderFiles(host.StateDir).ReadJson<T>(name, SyncProfile.Json);
    private readonly Dictionary<string, string> _written = new();
    private readonly ConditionalWeakTable<ProfileFiles, Dictionary<string, string>> _writtenStates = new();

    /// <summary>Проход идёт раз в минуту — на диск пишется только то, что изменилось.</summary>
    private static bool IsNew(Dictionary<string, string> written, string name, byte[] data)
    {
        var hash = SyncCrypto.Hash(data);
        if (written.GetValueOrDefault(name) == hash) return false;
        written[name] = hash;
        return true;
    }

    private void WriteLocal<T>(string name, T value)
    {
        var data = Bytes(value);
        if (!dry && IsNew(_written, name, data)) new FolderFiles(host.StateDir).WriteChecked(name, data);
    }

    private void WriteState(ProfileFiles files, string name, SyncState state)
    {
        var data = Bytes(state);
        if (!dry && IsNew(_writtenStates.GetOrCreateValue(files), name, data)) files.Write(name, data);
    }

    /// <summary>Файл другого устройства; у профиля с паролем — ещё и под ключом профиля. null — нет или не открывается.</summary>
    private async Task<byte[]?> ReadRemoteAsync(string dev, string name, byte[]? privateKey, CancellationToken ct)
    {
        var path = Path(dev, name);
        if ((await store.GetAsync(path, null, ct)).Data is not { } data) return null;
        return Unwrap(SyncCrypto.Open(key, path, data), privateKey);
    }

    /// <summary>Первый байт — закрыт ли файл ещё и ключом профиля.</summary>
    private static byte[]? Unwrap(byte[] data, byte[]? privateKey)
    {
        if (data.Length == 0) return null;
        if (data[0] == 0) return data[1..];
        if (privateKey == null) return null;
        try { return ProfileVault.OpenBytes(data[1..], privateKey); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidDataException) { return null; }
    }

    private static byte[] Wrap(byte[] data, string? publicKey) =>
        publicKey == null ? [0, .. data] : [1, .. ProfileVault.SealBytes(data, Convert.FromBase64String(publicKey))];

    /// <summary>Новые версии файла раздела у других устройств.</summary>
    private async Task<List<(string Dev, string Rev, Dictionary<string, SyncItem> Items)>> NewDocumentsAsync(string name, SyncState state, byte[]? privateKey, CancellationToken ct)
    {
        var result = new List<(string, string, Dictionary<string, SyncItem>)>();
        foreach (var (dev, remote) in _remotes)
        {
            if (!remote.Manifest.Files.TryGetValue(name, out var rev) || state.Seen.GetValueOrDefault(dev) == rev) continue;
            if (await ReadRemoteAsync(dev, name, privateKey, ct) is { } data) result.Add((dev, rev, Parse<SyncDocument>(data).Items));
        }
        return result;
    }

    private static void MergeAll(SyncState state, List<(string Dev, string Rev, Dictionary<string, SyncItem> Items)> documents)
    {
        foreach (var (dev, rev, items) in documents)
        {
            state.Merge(items, Now);
            state.Seen[dev] = rev;
        }
    }

    // ───────────────────────────── общее ─────────────────────────────

    private SyncState? _common;

    /// <summary>Общие данные, как их знает это устройство (для показа и для пароля профиля).</summary>
    public string? CommonValue(string itemKey)
    {
        var c = _common;
        if (c == null) return null;
        lock (c) return c.Items.TryGetValue(itemKey, out var it) ? it.Shared : null;
    }

    /// <summary>Удалённое на другом устройстве, но ещё живое здесь.</summary>
    public List<string> DeletedElsewhere(string prefix)
    {
        var c = _common;
        if (c == null) return [];
        lock (c) return c.Items.Where(i => i.Value is { X: true, HasL: true } && i.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(i => i.Key).ToList();
    }

    /// <summary>
    /// Оставить профиль, удалённый на другом устройстве, или вернуть его пропавшие ключи: он сам и всё, что ему принадлежит, снова живые, и для всех.
    /// Одним куском: проход не застанет профиль без ключей.
    /// </summary>
    public void RestoreProfile(string id)
    {
        if (_common is not { } c) return;
        lock (c) ProfileRecords.Restore(c, id, Now, device);
        Recheck(id);
    }

    /// <summary>Профиль удалён на другом устройстве (или в общих данных его ещё нет).</summary>
    public bool IsProfileDeleted(string id) => CommonValue(ProfileRecords.Profile + id) == null;

    /// <summary>Профили с паролем, чьи ключи пропали из общих данных: их файлы не отправляются (<see cref="ProfileRecords.LostKeys"/>).</summary>
    public List<string> LostKeys()
    {
        if (_common is not { } c) return [];
        lock (c) return ProfileRecords.LostKeys(c);
    }

    private async Task SyncCommonAsync(Dictionary<string, Outgoing> output, CancellationToken ct)
    {
        _common ??= ReadLocal<SyncState>("common.json")?.FromDisk() ?? new SyncState { IsNew = true };
        var state = _common;
        var documents = await NewDocumentsAsync("c", state, null, ct);
        var blobs = new Dictionary<string, Func<byte[]?>>();
        var local = await host.CaptureCommonAsync(state, blobs);
        Dictionary<string, string?> pending;
        lock (state)
        {
            var gone = ProfileRecords.DeletedWithProfile(state);
            var join = state.IsNew && documents.Count > 0;
            var profiles = ProfileRecords.Before(state);
            Diff(state, "c", local, join);
            var edits = ProfileRecords.Edits(state, profiles);
            MainName.Retype(state, edits, device);
            MergeAll(state, documents);
            ProfileRecords.MergeFields(state, edits, documents.Select(d => d.Items).ToList(), Now, device);
            if (join) MainName.KeepTyped(state, local, Now, device);
            ProfileRecords.RestoreRevived(state, gone, documents.Select(d => d.Items), Now, device);
            pending = state.Items.Where(i => i.Value.P).ToDictionary(i => i.Key, i => i.Value.Shared);
        }
        if (pending.Count > 0)
        {
            var done = await host.ApplyCommonAsync(pending, hash => BlobAsync("c", hash, null, ct));
            await host.FlushAsync();
            var after = await host.CaptureCommonAsync(state, blobs);
            lock (state)
                foreach (var k in done)
                    if (state.Items.TryGetValue(k, out var it) && it.P && it.Shared == pending[k])
                    {
                        it.SetLocal(after.GetValueOrDefault(k));
                        it.P = false;
                        SyncReport.Count(Report.Received, SyncReport.KindOf(k));
                    }
        }
        byte[] text;
        lock (state)
        {
            state.IsNew = false;
            WriteLocal("common.json", state.ForDisk());
            text = Document(state);
        }
        output["c"] = new(text, null);
        await PackAsync("c", state, null, blobs, null, output, ct);
    }

    private static byte[] Document(SyncState state) =>
        Bytes(new SyncDocument { Items = state.Items.OrderBy(i => i.Key, StringComparer.Ordinal).ToDictionary(i => i.Key, i => i.Value.Public()) });

    // ───────────────────────────── профиль ─────────────────────────────

    private const string MainState = "sync-p.json", HistoryState = "sync-h.json";
    private readonly ConditionalWeakTable<ProfileFiles, SyncState[]> _states = new();
    /// <summary>Файлы профиля, которые синхронизируются: значки приложений, вкладок и закладок.</summary>
    private static readonly string[] FileDirs = ["icons/", "bookmark-icons/", "tab-icons/"];
    /// <summary>Встроенная стартовая страница: её настройки и свои обои. По именам, а не папкой: рядом лежат резервные копии (.bak).</summary>
    private static readonly string[] TabloFiles = [SyncState.TabloDir + "settings.json", SyncState.TabloDir + "wallpaper"];

    private async Task SyncProfileAsync(ProfileInfo p, Dictionary<string, Outgoing> output, CancellationToken ct)
    {
        // Пароль профиля: у файлов в облаке тот, что в общих данных; своё устройство могло ещё не догнать.
        var crypto = CommonValue("pcrypto/" + p.Id) is { } c ? JsonSerializer.Deserialize<ProfileCrypto>(c, SyncProfile.Json) : null;
        var privateKey = host.PrivateKey(p.Id);
        try
        {
            if (crypto != null && p.Crypto?.PublicKey != crypto.PublicKey)
            {
                Skipped[p.Id] = L.T("sync.skipped.password_set_elsewhere", ("name", p.Name));
                return;
            }
            if (crypto == null && p.Crypto != null)
            {
                // Здесь у профиля пароль, а ключей в общих данных нет: файлы ушли бы закрытыми только паролем синхронизации.
                Skipped[p.Id] = IsProfileDeleted(p.Id)
                    ? L.T("sync.skipped.deleted_elsewhere", ("name", p.Name))
                    : L.T("sync.skipped.password_only_here", ("name", p.Name));
                return;
            }
            Skipped.TryRemove(p.Id, out _);
            var isOpen = await host.Ui(() => host.Tabs(p));
            var revs = string.Join('|', _remotes.OrderBy(r => r.Key, StringComparer.Ordinal)
                .Select(r => r.Key + r.Value.Manifest.Files.GetValueOrDefault("p-" + p.Id) + r.Value.Manifest.Files.GetValueOrDefault("h-" + p.Id)))
                + "|" + crypto?.PublicKey; // задали или сняли пароль — в облаке не должно остаться прежних файлов
            if (isOpen == null && _checked.GetValueOrDefault(p.Id) == revs && _published!.Files.ContainsKey("p-" + p.Id)) return;
            var data = await host.Ui(() =>
            {
                if (host.OpenProfile(p) is not { } live) return null;
                SyncProfile.FixIds(live.Bar);
                return live.Copy();
            });
            if (data == null) return;
            var files = data.Files;
            var publicKey = crypto?.PublicKey;

            if (!_states.TryGetValue(files, out var states))
            {
                states = [Load(MainState), Load(HistoryState)];
                if (isOpen != null) _states.AddOrUpdate(files, states);
            }
            SyncState Load(string name) => files.ReadJson<SyncState>(name, SyncProfile.Json) ?? new SyncState { IsNew = true };
            var (main, history) = (states[0], states[1]);

            var blobs = new Dictionary<string, Func<byte[]?>>();
            var ok = await SyncPartAsync(p, data, main, "p-" + p.Id, false, blobs, privateKey, ct)
                     & await SyncPartAsync(p, data, history, "h-" + p.Id, true, blobs, privateKey, ct);
            if (!ok) return;
            // Картинки, которые пока не скачались, остаются ждать — такой профиль сверяется снова.
            if (isOpen == null && !main.Items.Values.Any(i => i.P)) _checked[p.Id] = revs;

            output["p-" + p.Id] = new(Document(main), publicKey);
            // Профилю задали или сняли пароль — тихие файлы не ждут: в облаке не должно остаться открытых.
            var quiet = _published!.Blobs.TryGetValue(p.Id, out var sealedAs) && sealedAs.ContainsKey(SealMark(publicKey));
            output["h-" + p.Id] = new(Document(history), publicKey, quiet);
            if (isOpen != null)
            {
                await ReadTabsAsync(p.Id, privateKey, ct);
                if (await CloseAskedTabsAsync(p, isOpen, privateKey, ct))
                {
                    isOpen = await host.Ui(() => host.Tabs(p)) ?? [];
                    quiet = false; // просивший ждёт ответа
                }
                output["t-" + p.Id] = new(Bytes(isOpen.Where(IsWeb).ToList()), publicKey, quiet) { Items = isOpen.Count(IsWeb) };
                var asked = TabRequests.Prune(files, _remotes.ContainsKey, dev => TabsOf(dev, p.Id));
                if (asked.Count > 0 || _published.Files.ContainsKey("q-" + p.Id)) output["q-" + p.Id] = new(Bytes(asked), publicKey) { Items = asked.Values.Sum(a => a.Count) };
            }
            await PackAsync(p.Id, main, publicKey, blobs, privateKey, output, ct);

            if (crypto == null && (!_published!.ExtensionData.TryGetValue(p.Id, out var sent) || DateTime.UtcNow - sent > ExtensionDataEvery)
                && await host.ExtensionDataAsync(p) is { } extensions)
            {
                foreach (var (id, zip) in extensions) output["x-" + p.Id + "-" + id] = new(zip, null);
                _published.ExtensionData[p.Id] = DateTime.UtcNow;
            }
        }
        finally { if (privateKey != null) Array.Clear(privateKey); }
    }

    /// <summary>
    /// У профиля в общих данных есть пароль — в своей папке облака не должно остаться его файлов, закрытых только паролем синхронизации. Пароль могли
    /// задать на другом устройстве, а здесь его ещё не ввели, или профиль закрыт: прочитать его данные нельзя, но для этого и не нужно. Прежние
    /// файлы берутся из своей папки и закрываются открытым ключом профиля. Содержание то же, поэтому ни у кого ничего не пропадает и не меняется;
    /// данные на этом устройстве не трогаются. Как на Android (SyncEngine.reseal).
    /// </summary>
    private async Task SealOwnAsync(string id, Dictionary<string, Outgoing> output, CancellationToken ct)
    {
        if (dry || CommonValue("pcrypto/" + id) is not { } value || JsonSerializer.Deserialize<ProfileCrypto>(value, SyncProfile.Json)?.PublicKey is not { Length: > 0 } publicKey) return;
        var published = _published!;
        var mark = SealMark(publicKey);
        foreach (var name in new[] { "p-", "h-", "t-", "q-" }.Select(kind => kind + id))
        {
            if (!published.Files.TryGetValue(name, out var rev) || published.Sealed.GetValueOrDefault(name) == mark) continue;
            if (output.TryGetValue(name, out var fresh))
            {
                // Ключ профиля входит в версию: совпала — в облаке уже закрытый этим ключом. Нет — уходит сейчас, пяти минут не ждёт.
                if (fresh.Rev == rev) published.Sealed[name] = mark;
                else output[name] = fresh with { Quiet = false };
            }
            else if (await OwnOpenAsync(name, ct) is { } data) output[name] = new(data, publicKey) { Resealed = true };
            else published.Sealed[name] = mark;
        }
        // Картинки. Где они лежат, известно и здесь, а отметка SealMark(null) говорит, что пачки открытые. Указатель уходит последним: оборвалось раньше —
        // в следующий раз всё повторится с прежних пачек, они удаляются только после manifest.
        if (output.ContainsKey("b-" + id) || !published.Files.ContainsKey("b-" + id) || !published.Blobs.TryGetValue(id, out var known) || !known.ContainsKey(SealMark(null))) return;
        var index = new Dictionary<string, BlobPlace> { [mark] = new("", 0, 0) };
        var old = known.Where(b => b.Value.Pack.StartsWith("k-", StringComparison.Ordinal)).GroupBy(b => b.Value.Pack).ToList();
        foreach (var places in old)
        {
            if (await OwnOpenAsync(places.Key, ct) is not { } data) continue; // пачки нет — картинки уйдут заново, когда профиль откроют
            var name = "k-" + Guid.NewGuid().ToString("N");
            output[name] = new(data, publicKey) { Resealed = true };
            foreach (var (hash, place) in places) index[hash] = new BlobPlace(name, place.Offset, place.Length);
        }
        output["b-" + id] = new(Bytes(index), publicKey) { Resealed = true };
        _newBlobs[id] = index;
        _ownPacks = [.. _ownPacks.Union(old.Select(g => g.Key))];
    }

    /// <summary>Содержимое своего файла в облаке, если ключом профиля он не закрыт; null — закрыт или его нет.</summary>
    private async Task<byte[]?> OwnOpenAsync(string name, CancellationToken ct)
    {
        var path = Path(device, name);
        if ((await store.GetAsync(path, null, ct)).Data is not { } data) return null;
        return SyncCrypto.Open(key, path, data) is { Length: > 0 } content && content[0] == 0 ? content[1..] : null;
    }

    /// <summary>Сверяет часть профиля (данные или историю). false — ждём решения пользователя.</summary>
    private async Task<bool> SyncPartAsync(ProfileInfo p, SyncProfile data, SyncState state, string name, bool isHistory,
        Dictionary<string, Func<byte[]?>> blobs, byte[]? privateKey, CancellationToken ct)
    {
        var documents = await NewDocumentsAsync(name, state, privateKey, ct);
        var join = state.IsNew && documents.Count > 0;
        if (join && !isHistory)
        {
            // Такие же приложения и закладки уже есть в облаке — берём их Id, чтобы не удвоились.
            var union = new SyncState();
            foreach (var d in documents) union.Merge(d.Items, Now);
            data = await host.Ui(() =>
            {
                if (host.OpenProfile(p) is not { } live) return data;
                if (live.AdoptIds(union.Items)) host.CommitProfile(p, live, false);
                return live.Copy();
            });
            // Табло здесь ещё не меняли, а у профиля на других устройствах оно уже есть (нет файла — русское): верх берёт оно, иначе здешний
            // набор плиток заменил бы его там.
            if (!dry && TabloDefaults.IsStarter(data.Files.Read(TabloFiles[0])))
            {
                data.Files.Delete(TabloFiles[0]);
                await host.Ui(() => { host.FilesChanged(p, [TabloFiles[0]]); return true; });
            }
        }
        var local = isHistory ? data.CaptureHistory() : data.Capture();
        if (!isHistory)
        {
            CaptureFiles(data.Files, local, blobs);
            var missing = state.Missing(local).Where(k => k.StartsWith("bm/", StringComparison.Ordinal) || k.StartsWith("site/", StringComparison.Ordinal)).ToList();
            var had = state.Items.Count(i => i.Value.Expected != null && (i.Key.StartsWith("bm/", StringComparison.Ordinal) || i.Key.StartsWith("site/", StringComparison.Ordinal)));
            if (missing.Count >= 20 && missing.Count * 2 >= had)
            {
                // Разом пропало больше половины: то ли удалили, то ли испортился файл. Не разносим это по устройствам молча.
                if (await host.ConfirmMassDeleteAsync(p, missing.Count) is not { } delete) return false;
                if (!delete)
                    foreach (var (_, it) in state.Items.Where(i => i.Value.Expected != null && !local.ContainsKey(i.Key)))
                    {
                        it.HasL = true;
                        it.L = null;
                        it.P = true;
                    }
            }
        }
        else TrimMissing(state, local);
        Diff(state, name, local, join);
        MergeAll(state, documents);
        if (isHistory) Trim(state);

        var pending = state.Items.Where(i => i.Value.P).ToDictionary(i => i.Key, i => i.Value.Shared);
        var filePending = pending.Where(k => k.Key.StartsWith("f/", StringComparison.Ordinal)).ToList();
        foreach (var (k, _) in filePending) pending.Remove(k);
        if (pending.Count > 0)
        {
            var result = await host.Ui(() =>
            {
                // Пользователь мог что-то поменять, пока мы сверяли: применяем к тому, что есть сейчас, и смотрим разницу.
                if (host.OpenProfile(p) is not { } live || live.Files != data.Files && live.Files is VaultFiles) return null;
                var before = isHistory ? live.CaptureHistory() : live.Capture();
                if (isHistory) live.ApplyHistory(pending); else live.Apply(pending);
                host.CommitProfile(p, live, isHistory);
                return new[] { before, isHistory ? live.CaptureHistory() : live.Capture() };
            });
            if (result == null) return false;
            var (before, after) = (result[0], result[1]);
            foreach (var (k, it) in state.Items)
            {
                if (k.StartsWith("f/", StringComparison.Ordinal)) continue;
                var value = after.GetValueOrDefault(k);
                if (pending.ContainsKey(k)) { it.SetLocal(value); it.P = false; SyncReport.Count(Report.Received, SyncReport.KindOf(k)); }
                else if (before.GetValueOrDefault(k) != value) it.SetLocal(value); // порядок и папки, которые применение поправило само
            }
        }
        if (filePending.Count > 0) await ApplyFilesAsync(p, data.Files, state, filePending, privateKey, ct);
        await host.FlushAsync(); // сначала данные, потом состояние: сбой между ними не примет старое за новую правку
        state.IsNew = false;
        WriteState(data.Files, isHistory ? HistoryState : MainState, state);
        return true;
    }

    /// <summary>История ограничена: старое, вытесненное новым, не «удалено», а просто больше не хранится.</summary>
    private static void TrimMissing(SyncState state, Dictionary<string, string> local)
    {
        if (local.Count < SyncProfile.HistoryMax) return;
        var oldest = local.Values.Min(SyncProfile.HistoryTime);
        foreach (var k in state.Missing(local).ToList())
            if (SyncProfile.HistoryTime(state.Items[k].V!) <= oldest) state.Items.Remove(k);
    }

    private static void Trim(SyncState state)
    {
        var live = state.Items.Where(i => !i.Value.X).ToList();
        if (live.Count <= SyncProfile.HistoryMax) return;
        foreach (var (k, _) in live.OrderByDescending(i => SyncProfile.HistoryTime(i.Value.V!)).ThenBy(i => i.Key, StringComparer.Ordinal).Skip(SyncProfile.HistoryMax))
            state.Items.Remove(k);
    }

    // ───────────────────────────── значки и другие файлы ─────────────────────────────

    private void CaptureFiles(ProfileFiles files, Dictionary<string, string> map, Dictionary<string, Func<byte[]?>> blobs)
    {
        var cache = _hashes.GetOrCreateValue(files);
        foreach (var path in FileDirs.SelectMany(files.List).Concat(files.List(SyncState.TabloDir).Where(TabloFiles.Contains)).ToList())
        {
            if (path.EndsWith(".tmp", StringComparison.Ordinal)) continue;
            string hash;
            if (files is FolderFiles folderFiles)
            {
                var info = new FileInfo(folderFiles.PathOf(path));
                if (!info.Exists) continue;
                if (cache.TryGetValue(path, out var known) && known.Length == info.Length && known.Time == info.LastWriteTimeUtc) hash = known.Hash;
                else
                {
                    if (files.Read(path) is not { } b) continue;
                    hash = SyncCrypto.Hash(b);
                    cache[path] = (info.Length, info.LastWriteTimeUtc, hash);
                }
            }
            else
            {
                if (files.Read(path) is not { } b) continue;
                hash = SyncCrypto.Hash(b);
            }
            map["f/" + path] = SyncProfile.Text("b:" + hash);
            blobs[hash] = () => files.Read(path);
        }
    }

    private static readonly Regex BlobRef = new("b:([0-9a-f]{40})", RegexOptions.Compiled);
    public static string? HashOf(string? value) => value != null && BlobRef.Match(value) is { Success: true } m ? m.Groups[1].Value : null;
    private static bool HasBlob(string itemKey) =>
        itemKey.StartsWith("f/", StringComparison.Ordinal) || itemKey.StartsWith("avatar/", StringComparison.Ordinal) || itemKey.StartsWith("ext/", StringComparison.Ordinal);

    private async Task ApplyFilesAsync(ProfileInfo p, ProfileFiles files, SyncState state, List<KeyValuePair<string, string?>> pending, byte[]? privateKey, CancellationToken ct)
    {
        var done = new List<string>();
        foreach (var (k, value) in pending)
        {
            var path = k[2..];
            // Имя пришло из облака: только известные папки и без выхода наружу.
            if (!FileDirs.Any(d => path.StartsWith(d, StringComparison.Ordinal)) && !TabloFiles.Contains(path) || path.Contains("..") || path.IndexOfAny(['\\', ':']) >= 0) { state.Items[k].P = false; continue; }
            if (value == null) files.Delete(path);
            else
            {
                if (HashOf(value) is not { } hash || await BlobAsync(p.Id, hash, privateKey, ct) is not { } bytes) continue; // попробуем в следующий раз
                files.Write(path, bytes);
            }
            state.Items[k].SetLocal(value);
            state.Items[k].P = false;
            SyncReport.Count(Report.Received, SyncReport.KindOf(k));
            done.Add(path);
        }
        if (done.Count > 0) await host.Ui(() => { host.FilesChanged(p, done); return true; });
    }

    /// <summary>Содержимое по отпечатку — из пачек других устройств.</summary>
    private async Task<byte[]?> BlobAsync(string group, string hash, byte[]? privateKey, CancellationToken ct)
    {
        foreach (var (dev, remote) in _remotes)
        {
            var name = "b-" + group;
            if (!remote.Manifest.Files.TryGetValue(name, out var rev)) continue;
            if (!remote.Blobs.TryGetValue(group, out var index) || index.Rev != rev)
            {
                if (await ReadRemoteAsync(dev, name, privateKey, ct) is not { } data) continue;
                remote.Blobs[group] = index = (rev, Parse<Dictionary<string, BlobPlace>>(data));
            }
            if (!index.Index.TryGetValue(hash, out var place)) continue;
            var path = Path(dev, place.Pack);
            if (!_packs.TryGetValue(path, out var pack))
            {
                if (await ReadRemoteAsync(dev, place.Pack, privateKey, ct) is not { } data) continue;
                if (_packs.Values.Sum(x => (long)x.Length) > 64 * 1024 * 1024) _packs.Clear();
                _packs[path] = pack = data;
            }
            if (place.Offset < 0 || place.Length < 0 || (long)place.Offset + place.Length > pack.Length) continue;
            var bytes = pack.AsSpan(place.Offset, place.Length).ToArray();
            if (SyncCrypto.Hash(bytes) == hash) return bytes;
        }
        return null;
    }

    private static string SealMark(string? publicKey) => "seal:" + (publicKey == null ? "" : SyncCrypto.Hash(System.Text.Encoding.UTF8.GetBytes(publicKey)));

    /// <summary>Готовит к отправке пачки с картинками, которых в своей папке облака ещё нет.</summary>
    private async Task PackAsync(string group, SyncState state, string? publicKey, Dictionary<string, Func<byte[]?>> blobs, byte[]? privateKey,
        Dictionary<string, Outgoing> output, CancellationToken ct)
    {
        var index = _published!.Blobs.TryGetValue(group, out var known) ? new Dictionary<string, BlobPlace>(known) : new();
        // Пароль профиля задали или сняли — его картинки закрываются (или открываются) заново.
        var seal = SealMark(publicKey);
        if (!index.ContainsKey(seal)) index.Clear();
        index[seal] = new BlobPlace("", 0, 0);
        var needed = state.Items.Where(i => !i.Value.X && HasBlob(i.Key)).Select(i => HashOf(i.Value.V)).OfType<string>().Distinct().Where(h => !index.ContainsKey(h)).ToList();
        using var pack = new MemoryStream();
        var places = new List<(string Hash, int Offset, int Length)>();
        void Close()
        {
            if (places.Count == 0) return;
            var name = "k-" + Guid.NewGuid().ToString("N");
            foreach (var (hash, offset, length) in places) index[hash] = new BlobPlace(name, offset, length);
            output[name] = new(pack.ToArray(), publicKey);
            pack.SetLength(0);
            places.Clear();
        }
        foreach (var hash in needed)
        {
            var bytes = blobs.TryGetValue(hash, out var read) ? await Task.Run(read, ct) : null;
            if (bytes == null || SyncCrypto.Hash(bytes) != hash) bytes = await BlobAsync(group, hash, privateKey, ct);
            if (bytes == null) continue; // файла пока нет нигде — отправим, когда появится
            places.Add((hash, (int)pack.Length, bytes.Length));
            pack.Write(bytes);
            if (pack.Length >= PackSize) Close();
        }
        Close();
        output["b-" + group] = new(Bytes(index), publicKey);
        _newBlobs[group] = index;
    }

    private readonly Dictionary<string, Dictionary<string, BlobPlace>> _newBlobs = new();

    // ───────────────────────────── отправка ─────────────────────────────

    /// <summary>Прошлая отправка оборвалась: manifest ещё не говорит о том, что уже записано.</summary>
    private bool _unfinished;

    /// <summary>Отправляет изменившиеся файлы: сначала данные, последним — manifest, чтобы другие не увидели половину.</summary>
    private async Task PublishAsync(Dictionary<string, Outgoing> output, bool force, CancellationToken ct)
    {
        var published = _published!;
        var changed = new List<(string Name, Outgoing File, string Rev)>();
        foreach (var (name, file) in output)
        {
            var rev = file.Rev;
            if (file.Resealed || name.StartsWith("k-", StringComparison.Ordinal) || published.Files.GetValueOrDefault(name) != rev) changed.Add((name, file, rev));
        }
        var profiles = (await host.Ui(host.Profiles)).Select(p => p.Id).ToHashSet();
        var stale = published.Files.Keys.Where(n => n.Length > 2 && n[0] is 'p' or 'h' or 't' or 'q' or 'b' or 'x' && n[1] == '-' && n != "b-c"
            && !profiles.Any(id => n[2..] == id || n.StartsWith("x-" + id + "-", StringComparison.Ordinal) && CommonValue("pcrypto/" + id) == null)).ToList();
        // История и вкладки меняются на каждой странице: они уходят через пять минут после изменения (или сразу — force) и не едут
        // попутно с другими. Первый раз — вместе со всем.
        bool Quiet((string Name, Outgoing File, string Rev) x) => x.File.Quiet && published.Files.ContainsKey(x.Name);
        if (!changed.Any(Quiet)) _quietSince = null;
        else _quietSince ??= DateTime.UtcNow;
        Waiting = _quietSince != null && !force && DateTime.UtcNow - _quietSince < QuietEvery;
        if (Waiting) changed.RemoveAll(Quiet);
        var call = Call;
        if (changed.Count == 0 && stale.Count == 0 && !_unfinished && call == _sentCall) return;

        _unfinished = true;
        foreach (var (name, file, rev) in changed.OrderBy(x => x.Name.StartsWith("b-", StringComparison.Ordinal)))
        {
            var path = Path(device, name);
            var sealedData = SyncCrypto.Seal(key, path, Wrap(file.Data, file.PublicKey));
            await store.PutAsync(path, sealedData, ct);
            _sentBytes += sealedData.Length;
            if (!name.StartsWith("k-", StringComparison.Ordinal))
            {
                published.Files[name] = rev;
                if (file.PublicKey != null) published.Sealed[name] = SealMark(file.PublicKey); else published.Sealed.Remove(name);
            }
            // Указатель картинок отправлен — их пачки уже в облаке, после обрыва второй раз не уйдут.
            if (name.StartsWith("b-", StringComparison.Ordinal) && _newBlobs.TryGetValue(name[2..], out var index)) published.Blobs[name[2..]] = index;
        }
        foreach (var n in stale)
        {
            published.Files.Remove(n);
            published.Sealed.Remove(n);
        }
        _newBlobs.Clear();

        var manifest = new SyncManifest { Name = deviceName, Utc = DateTime.UtcNow, Files = new(published.Files), Requests = requests?.Own(), Call = call };
        var manifestPath = Path(device, "manifest");
        await store.PutAsync(manifestPath, SyncCrypto.Seal(key, manifestPath, Bytes(manifest)), ct);
        WriteLocal("published.json", published);
        _unfinished = false;
        _sentCall = call;
        if (!Waiting) _quietSince = null;
        foreach (var (name, file, _) in changed)
        {
            if (file.Resealed) continue;
            if (_unsent.Remove(name, out var counts)) foreach (var (kind, n) in counts) SyncReport.Count(Report.Sent, kind, n);
            if (name.StartsWith("t-", StringComparison.Ordinal)) SyncReport.Count(Report.Sent, "tabs", output[name].Items);
            if (name.StartsWith("q-", StringComparison.Ordinal) && output[name].Items > 0) SyncReport.Count(Report.Sent, "close_requests", output[name].Items);
        }
        foreach (var n in stale) await store.DeleteAsync(Path(device, n), ct);
    }

    // ───────────────────────────── прочее ─────────────────────────────

    private static bool IsWeb(TabState t) =>
        t.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private List<TabState>? TabsOf(string dev, string profileId)
    {
        lock (_remotes) return _remotes.TryGetValue(dev, out var r) && r.Tabs.TryGetValue(profileId, out var t) ? t.Tabs : null;
    }

    /// <summary>Вкладки этого профиля на других устройствах, как они прочитаны последним проходом (без сети). Свежие устройства первыми.</summary>
    public List<DeviceTabs> OtherTabs(string profileId)
    {
        lock (_remotes)
            return _remotes.Where(r => r.Value.Tabs.ContainsKey(profileId)).OrderByDescending(r => r.Value.Manifest.Utc)
                .Select(r => new DeviceTabs { DeviceId = r.Key, Device = r.Value.Manifest.Name, Utc = r.Value.Manifest.Utc, Tabs = r.Value.Tabs[profileId].Tabs }).ToList();
    }

    /// <summary>Читает вкладки других устройств, где они изменились.</summary>
    private async Task ReadTabsAsync(string profileId, byte[]? privateKey, CancellationToken ct)
    {
        var name = "t-" + profileId;
        foreach (var (dev, remote) in _remotes)
        {
            if (!remote.Manifest.Files.TryGetValue(name, out var rev))
            {
                lock (_remotes) if (remote.Tabs.ContainsKey(profileId)) remote.Tabs[profileId] = ("", []);
                continue;
            }
            var known = remote.Tabs.TryGetValue(profileId, out var have);
            if (known && have.Rev == rev || await ReadRemoteAsync(dev, name, privateKey, ct) is not { } data) continue;
            var tabs = Parse<List<TabState>>(data).Where(IsWeb).ToList();
            foreach (var t in tabs) if (!TabRequests.IsId(t.Id)) t.Id = null;
            lock (_remotes) remote.Tabs[profileId] = (rev, tabs);
            if (known) Report.TabsFrom.Add(remote.Manifest.Name); // первый раз после запуска — не новость
        }
    }

    /// <summary>Другие устройства просят закрыть вкладки здесь. true — что-то закрыли.</summary>
    private async Task<bool> CloseAskedTabsAsync(ProfileInfo p, List<TabState> open, byte[]? privateKey, CancellationToken ct)
    {
        var name = "q-" + p.Id;
        var closed = false;
        foreach (var (dev, remote) in _remotes)
        {
            if (!remote.Manifest.Files.TryGetValue(name, out var rev) || remote.Asked.GetValueOrDefault(p.Id) == rev) continue;
            if (await ReadRemoteAsync(dev, name, privateKey, ct) is not { } data) continue;
            var asked = Parse<Dictionary<string, List<TabRequest>>>(data).GetValueOrDefault(device) ?? [];
            // Вкладка ушла на другой адрес — ею здесь пользуются, не трогаем.
            var match = asked.Where(r => open.Any(t => t.Id == r.Id && t.Url == r.Url)).ToList();
            if (match.Count > 0)
            {
                await host.Ui(() => { host.CloseTabs(p, match); return true; });
                SyncReport.Count(Report.Received, "closed_tabs", match.Count);
                closed = true;
            }
            remote.Asked[p.Id] = rev;
        }
        return closed;
    }

    /// <summary>Данные расширения с другого устройства (самые свежие) — для первого переноса.</summary>
    public async Task<byte[]?> ExtensionDataAsync(string profileId, string extensionId, CancellationToken ct = default)
    {
        var name = "x-" + profileId + "-" + extensionId;
        foreach (var (dev, _) in _remotes.Where(r => r.Value.Manifest.Files.ContainsKey(name)).OrderByDescending(r => r.Value.Manifest.Utc).ToList())
            if (await ReadRemoteAsync(dev, name, null, ct) is { } data) return data;
        return null;
    }

    /// <summary>Удаляет из облака папку этого устройства (чужие не трогает).</summary>
    public async Task DeleteOwnAsync(CancellationToken ct = default)
    {
        foreach (var k in (await store.ListAsync(_root + device + "/", ct)).OrderByDescending(k => k.EndsWith("/manifest", StringComparison.Ordinal))) await store.DeleteAsync(k, ct);
        _published = NewPublished();
        WriteLocal("published.json", _published);
    }

    /// <summary>Проверка связи: пробный файл записать, прочитать, удалить; пароль — по файлам других устройств.</summary>
    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        LoadPublished();
        var name = Path(device, "test");
        var probe = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64);
        await store.PutAsync(name, SyncCrypto.Seal(key, name, probe), ct);
        try
        {
            if ((await store.GetAsync(name, null, ct)).Data is not { } back || !SyncCrypto.Open(key, name, back).AsSpan().SequenceEqual(probe))
                throw new S3Exception(L.T("sync.errors.probe_mismatch"));
        }
        finally { await store.DeleteAsync(name, ct); }
        _listed = default;
        await ReadManifestsAsync(true, ct);
        return _remotes.Count == 0 ? L.T("sync.check.ok_no_devices")
            : L.T("sync.check.ok_devices", ("devices", string.Join(", ", _remotes.Values.Select(r => L.Quoted(r.Manifest.Name)))));
    }
}

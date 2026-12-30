using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>What sync needs from the program. "On the UI thread" means inside <see cref="Ui{T}"/>.</summary>
public interface ISyncHost
{
    /// <summary>Folder for the sync state (not of a profile).</summary>
    string StateDir { get; }
    Task<T> Ui<T>(Func<T> f);

    /// <summary>Shared: settings, profile list, extensions. blobs: content of the files that records refer to.</summary>
    Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs);
    /// <summary>Applies the shared data; returns what was applied (or is deliberately not applied here). The rest will be offered again.</summary>
    Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob);

    /// <summary>On the UI thread.</summary>
    List<ProfileInfo> Profiles();
    /// <summary>On the UI thread: the profile data itself (live for the open one); null: unavailable now (closed with a password, a change is in progress).</summary>
    SyncProfile? OpenProfile(ProfileInfo p);
    /// <summary>On the UI thread: show and save what was applied to the data.</summary>
    void CommitProfile(ProfileInfo p, SyncProfile data, bool history);
    void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths);
    /// <summary>Wait for the data to be written to disk.</summary>
    Task FlushAsync();
    /// <summary>Private key of an open password-protected profile (a copy).</summary>
    byte[]? PrivateKey(string profileId);
    /// <summary>On the UI thread: the open tabs of a profile; null: the profile is closed.</summary>
    List<TabState>? Tabs(ProfileInfo p);
    /// <summary>On the UI thread: close the tabs that another device asked to close.</summary>
    void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs);
    /// <summary>Many bookmarks or apps disappeared: true: delete everywhere, false: restore from the cloud, null: decide later.</summary>
    Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count);
    /// <summary>Extension data files for the first transfer (extension → archive); they change rarely.</summary>
    Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p);
}

/// <summary>
/// Sync of profiles, settings, bookmarks, history and extensions through S3 storage.
///
/// Each device writes only into its own folder devices/&lt;id&gt; and keeps there a full copy of the shared data; other folders it only
/// reads. So simultaneous writes do not collide, and the loss of others' (or all) files deletes nothing here.
/// The data is split into records (SyncItem), each with a modification time; on merging the later one wins.
/// Device files: manifest (list of versions, written last), c is the shared data, p-/h-/t-/b-&lt;profile&gt; are data, history, tabs
/// and the image index, k-* are image packs (never change), x-* are extension data.
/// dry: a size estimate: writes nothing on this device.
/// Files of a password-protected profile are additionally closed with its key: without the profile password they cannot be read even with the sync password.
/// </summary>
public sealed class SyncEngine(ISyncHost host, IObjectStore store, byte[] key, string folder, string device, string deviceName, bool dry = false, RequestStats? requests = null)
{
    /// <summary>A file to send. Quiet: changes constantly (history, tabs): leaves after five minutes and does not ride along with others.</summary>
    private sealed record Outgoing(byte[] Data, string? PublicKey, bool Quiet = false)
    {
        /// <summary>How many tabs or requests are inside, for the journal.</summary>
        public int Items { get; init; }
        /// <summary>The same as already lies in the cloud, only under the profile key (<see cref="SealOwnAsync"/>): in the journal it is not news.</summary>
        public bool Resealed { get; init; }
        /// <summary>Version is from the source data: under the profile key the ciphertext is different every time.</summary>
        public string Rev => SyncCrypto.Hash([.. Data, .. System.Text.Encoding.UTF8.GetBytes(PublicKey ?? "")]);
    }

    private sealed class Published
    {
        /// <summary>Key fingerprint: if the password, bucket or folder changed, everything is sent anew.</summary>
        public string Key { get; set; } = "";
        public Dictionary<string, string> Files { get; set; } = new();
        /// <summary>Section (c or a profile) → fingerprint → place in a pack.</summary>
        public Dictionary<string, Dictionary<string, BlobPlace>> Blobs { get; set; } = new();
        /// <summary>
        /// Files of password-protected profiles known to be closed with the profile key in the cloud: name → <see cref="SealMark"/>. What is not here
        /// (an earlier version did not record it) is checked once.
        /// </summary>
        public Dictionary<string, string> Sealed { get; set; } = new();
        /// <summary>When a profile's extension data was last sent.</summary>
        public Dictionary<string, DateTime> ExtensionData { get; set; } = new();
    }

    private sealed class Remote
    {
        public string? ETag;
        public SyncManifest Manifest = new();
        public readonly Dictionary<string, (string Rev, Dictionary<string, BlobPlace> Index)> Blobs = new();
        /// <summary>Tabs of profiles as last read.</summary>
        public readonly Dictionary<string, (string Rev, List<TabState> Tabs)> Tabs = new();
        /// <summary>Versions of requests to close tabs that have already been carried out.</summary>
        public readonly Dictionary<string, string> Asked = new();
        /// <summary>The call of this device that has already been answered here.</summary>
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
    /// <summary>Since what time history and tabs have been waiting to be sent.</summary>
    private DateTime? _quietSince;
    private long _sentBytes;

    /// <summary>Closed profiles already reconciled (and with which versions of others' files): while there is nothing new in the cloud, they are not read again.</summary>
    private readonly ConcurrentDictionary<string, string> _checked = new();

    /// <summary>Profiles that are not reconciled here, and why (id → text).</summary>
    public ConcurrentDictionary<string, string> Skipped { get; } = new();
    /// <summary>How many bytes have been sent over the whole run of the program.</summary>
    public long SentBytes => _sentBytes;
    /// <summary>A call to other devices to send everything now; a new value goes with the next pass. Do not change during a pass.</summary>
    public string? Call { get; set; }
    private string? _sentCall;
    /// <summary>There are changes whose sending is postponed (history and tabs).</summary>
    public bool Waiting { get; private set; }
    public IReadOnlyList<(string Id, string Name, DateTime Utc)> OtherDevices => _remotes.Select(r => (r.Key, r.Value.Manifest.Name, r.Value.Manifest.Utc)).ToList();

    /// <summary>What was sent and received in the last pass (for the journal). What was not sent carries over to the next.</summary>
    public SyncReport Report { get; private set; } = new();
    /// <summary>Own changes that have not gone out yet: file → kind → how many.</summary>
    private readonly Dictionary<string, Dictionary<string, int>> _unsent = new();

    /// <summary>Counts the changes found by Diff.</summary>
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

    /// <summary>Data of a closed profile could have changed: reconcile it next time.</summary>
    public void Recheck(string profileId) => _checked.TryRemove(profileId, out _);

    private string Path(string dev, string name) => _root + dev + "/" + name;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ───────────────────────────── pass ─────────────────────────────

    /// <summary>One pass: read what is new at others, merge, apply here, send own.</summary>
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
            await PublishAsync(output, force || calls.Count > 0, ct); // being called: tabs and history leave at once
            WriteLocal("published.json", _published!); // what turned out already closed; sending up to this point is finished
            foreach (var (remote, call) in calls) remote.Answered = call; // only now: if interrupted, we answer next time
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

    /// <summary>Own image packs that nothing refers to any more (password changed, previous sending was interrupted).</summary>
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
            // Our own files are not in the cloud (it was cleared, the bucket changed): send everything anew. Nothing is deleted here.
            if (!found.Contains(device) && _published!.Files.Count > 0) _published = NewPublished();
            else ForgetLost(all.ToHashSet());
            lock (_remotes) // OtherTabs reads them from the UI thread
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

    /// <summary>
    /// Some of our files disappeared though the manifest is there: another device removed this one from sync (<see cref="RemoveDeviceAsync"/>)
    /// and we wrote a manifest before noticing it. They are sent again.
    /// </summary>
    private void ForgetLost(HashSet<string> names)
    {
        var published = _published!;
        bool Lost(string name) => !names.Contains(Path(device, name));
        var files = published.Files.Keys.Where(Lost).ToList();
        foreach (var n in files)
        {
            published.Files.Remove(n);
            published.Sealed.Remove(n);
        }
        if (files.Any(n => n.StartsWith("x-", StringComparison.Ordinal))) published.ExtensionData.Clear();
        var blobs = published.Blobs.Where(b => b.Value.Values.Any(p => p.Pack.Length > 0 && Lost(p.Pack))).Select(b => b.Key).ToList();
        foreach (var group in blobs) published.Blobs.Remove(group);
        if (files.Count == 0 && blobs.Count == 0) return;
        _checked.Clear(); // closed profiles are read again, there is something to send
        _unfinished = true;
    }

    private static T Parse<T>(byte[] data) => JsonSerializer.Deserialize<T>(data, SyncProfile.Json) ?? throw new InvalidDataException(L.T("sync.errors.empty_file"));
    private static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, SyncProfile.Json);

    private T? ReadLocal<T>(string name) where T : class => new FolderFiles(host.StateDir).ReadJson<T>(name, SyncProfile.Json);
    private readonly Dictionary<string, string> _written = new();
    private readonly ConditionalWeakTable<ProfileFiles, Dictionary<string, string>> _writtenStates = new();

    /// <summary>A pass runs once a minute: only what changed is written to disk.</summary>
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

    /// <summary>A file of another device; for a password-protected profile also under the profile key. null: absent or does not open.</summary>
    private async Task<byte[]?> ReadRemoteAsync(string dev, string name, byte[]? privateKey, CancellationToken ct)
    {
        var path = Path(dev, name);
        if ((await store.GetAsync(path, null, ct)).Data is not { } data) return null;
        return Unwrap(SyncCrypto.Open(key, path, data), privateKey);
    }

    /// <summary>The first byte says whether the file is also closed with the profile key.</summary>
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

    /// <summary>New versions of a section file at other devices.</summary>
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

    // ───────────────────────────── shared ─────────────────────────────

    private SyncState? _common;

    /// <summary>Shared data as this device knows it (for display and for the profile password).</summary>
    public string? CommonValue(string itemKey)
    {
        var c = _common;
        if (c == null) return null;
        lock (c) return c.Items.TryGetValue(itemKey, out var it) ? it.Shared : null;
    }

    /// <summary>Deleted on another device but still alive here.</summary>
    public List<string> DeletedElsewhere(string prefix)
    {
        var c = _common;
        if (c == null) return [];
        lock (c) return c.Items.Where(i => i.Value is { X: true, HasL: true } && i.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(i => i.Key).ToList();
    }

    /// <summary>
    /// Keep a profile deleted on another device, or return its lost keys: it and everything that belongs to it are alive again, and for everyone.
    /// In one piece: a pass will not catch the profile without keys.
    /// </summary>
    public void RestoreProfile(string id)
    {
        if (_common is not { } c) return;
        lock (c) ProfileRecords.Restore(c, id, Now, device);
        Recheck(id);
    }

    /// <summary>The profile was deleted on another device (or is not in the shared data yet).</summary>
    public bool IsProfileDeleted(string id) => CommonValue(ProfileRecords.Profile + id) == null;

    /// <summary>Password-protected profiles whose keys disappeared from the shared data: their files are not sent (<see cref="ProfileRecords.LostKeys"/>).</summary>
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

    // ───────────────────────────── profile ─────────────────────────────

    private const string MainState = "sync-p.json", HistoryState = "sync-h.json";
    private readonly ConditionalWeakTable<ProfileFiles, SyncState[]> _states = new();
    /// <summary>Profile files that are synced: icons of apps, tabs and bookmarks.</summary>
    private static readonly string[] FileDirs = ["icons/", "bookmark-icons/", "tab-icons/"];
    /// <summary>The built-in start page: its settings and own wallpaper. By names, not as a folder: backup copies (.bak) lie nearby.</summary>
    private static readonly string[] TabloFiles = [SyncState.TabloDir + "settings.json", SyncState.TabloDir + "wallpaper"];

    private async Task SyncProfileAsync(ProfileInfo p, Dictionary<string, Outgoing> output, CancellationToken ct)
    {
        // Profile password: for files in the cloud the one in the shared data applies; this device might not have caught up yet.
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
                // Here the profile has a password but there are no keys in the shared data: the files would leave closed only with the sync password.
                Skipped[p.Id] = IsProfileDeleted(p.Id)
                    ? L.T("sync.skipped.deleted_elsewhere", ("name", p.Name))
                    : L.T("sync.skipped.password_only_here", ("name", p.Name));
                return;
            }
            Skipped.TryRemove(p.Id, out _);
            var isOpen = await host.Ui(() => host.Tabs(p));
            var revs = string.Join('|', _remotes.OrderBy(r => r.Key, StringComparer.Ordinal)
                .Select(r => r.Key + r.Value.Manifest.Files.GetValueOrDefault("p-" + p.Id) + r.Value.Manifest.Files.GetValueOrDefault("h-" + p.Id)))
                + "|" + crypto?.PublicKey; // a password was set or removed: no old files must remain in the cloud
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
            // Images that have not downloaded yet keep waiting: such a profile is reconciled again.
            if (isOpen == null && !main.Items.Values.Any(i => i.P)) _checked[p.Id] = revs;

            output["p-" + p.Id] = new(Document(main), publicKey);
            // A profile was given a password or lost it: quiet files do not wait, no open ones must remain in the cloud.
            var quiet = _published!.Blobs.TryGetValue(p.Id, out var sealedAs) && sealedAs.ContainsKey(SealMark(publicKey));
            output["h-" + p.Id] = new(Document(history), publicKey, quiet);
            if (isOpen != null)
            {
                await ReadTabsAsync(p.Id, privateKey, ct);
                if (await CloseAskedTabsAsync(p, isOpen, privateKey, ct))
                {
                    isOpen = await host.Ui(() => host.Tabs(p)) ?? [];
                    quiet = false; // the one who asked is waiting for an answer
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
    /// The profile has a password in the shared data: its own cloud folder must not keep its files closed only with the sync password. The password could have been
    /// set on another device and not yet entered here, or the profile is closed: its data cannot be read, but that is not needed for this. The old
    /// files are taken from the own folder and closed with the profile's public key. The content is the same, so nobody loses anything and nothing changes;
    /// the data on this device is not touched. As on Android (SyncEngine.reseal).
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
                // The profile key is part of the version: if it matches, the cloud already holds it closed with this key. If not, it leaves now without waiting five minutes.
                if (fresh.Rev == rev) published.Sealed[name] = mark;
                else output[name] = fresh with { Quiet = false };
            }
            else if (await OwnOpenAsync(name, ct) is { } data) output[name] = new(data, publicKey) { Resealed = true };
            else published.Sealed[name] = mark;
        }
        // Images. Where they lie is known here too, and the SealMark(null) mark says the packs are open. The index goes last: if interrupted earlier,
        // next time everything repeats from the old packs, which are deleted only after the manifest.
        if (output.ContainsKey("b-" + id) || !published.Files.ContainsKey("b-" + id) || !published.Blobs.TryGetValue(id, out var known) || !known.ContainsKey(SealMark(null))) return;
        var index = new Dictionary<string, BlobPlace> { [mark] = new("", 0, 0) };
        var old = known.Where(b => b.Value.Pack.StartsWith("k-", StringComparison.Ordinal)).GroupBy(b => b.Value.Pack).ToList();
        foreach (var places in old)
        {
            if (await OwnOpenAsync(places.Key, ct) is not { } data) continue; // no pack: the images go anew when the profile is opened
            var name = "k-" + Guid.NewGuid().ToString("N");
            output[name] = new(data, publicKey) { Resealed = true };
            foreach (var (hash, place) in places) index[hash] = new BlobPlace(name, place.Offset, place.Length);
        }
        output["b-" + id] = new(Bytes(index), publicKey) { Resealed = true };
        _newBlobs[id] = index;
        _ownPacks = [.. _ownPacks.Union(old.Select(g => g.Key))];
    }

    /// <summary>Content of own file in the cloud if it is not closed with the profile key; null: it is closed or absent.</summary>
    private async Task<byte[]?> OwnOpenAsync(string name, CancellationToken ct)
    {
        var path = Path(device, name);
        if ((await store.GetAsync(path, null, ct)).Data is not { } data) return null;
        return SyncCrypto.Open(key, path, data) is { Length: > 0 } content && content[0] == 0 ? content[1..] : null;
    }

    /// <summary>Reconciles part of a profile (data or history). false: waiting for the user's decision.</summary>
    private async Task<bool> SyncPartAsync(ProfileInfo p, SyncProfile data, SyncState state, string name, bool isHistory,
        Dictionary<string, Func<byte[]?>> blobs, byte[]? privateKey, CancellationToken ct)
    {
        var documents = await NewDocumentsAsync(name, state, privateKey, ct);
        var join = state.IsNew && documents.Count > 0;
        if (join && !isHistory)
        {
            // The same apps and bookmarks are already in the cloud: take their Ids so they do not double.
            var union = new SyncState();
            foreach (var d in documents) union.Merge(d.Items, Now);
            data = await host.Ui(() =>
            {
                if (host.OpenProfile(p) is not { } live) return data;
                if (live.AdoptIds(union.Items)) host.CommitProfile(p, live, false);
                return live.Copy();
            });
            // The tablo has not been changed here yet, while the profile on other devices already has one (no file means the Russian set): it takes over, otherwise the local
            // set of tiles would replace it there.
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
                // More than half disappeared at once: either deleted or the file got corrupted. Do not spread this to devices silently.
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
                // The user may have changed something while we were reconciling: apply to what there is now and look at the difference.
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
                else if (before.GetValueOrDefault(k) != value) it.SetLocal(value); // order and folders that applying fixed by itself
            }
        }
        if (filePending.Count > 0) await ApplyFilesAsync(p, data.Files, state, filePending, privateKey, ct);
        await host.FlushAsync(); // data first, then state: a failure between them will not take the old for a new change
        state.IsNew = false;
        WriteState(data.Files, isHistory ? HistoryState : MainState, isHistory ? state : state.ForDisk());
        return true;
    }

    /// <summary>History is limited: the old pushed out by the new is not "deleted", just no longer stored.</summary>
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

    // ───────────────────────────── icons and other files ─────────────────────────────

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
            // The name came from the cloud: only known folders and no way outside.
            if (!FileDirs.Any(d => path.StartsWith(d, StringComparison.Ordinal)) && !TabloFiles.Contains(path) || path.Contains("..") || path.IndexOfAny(['\\', ':']) >= 0) { state.Items[k].P = false; continue; }
            if (value == null) files.Delete(path);
            else
            {
                if (HashOf(value) is not { } hash || await BlobAsync(p.Id, hash, privateKey, ct) is not { } bytes) continue; // try next time
                files.Write(path, bytes);
            }
            state.Items[k].SetLocal(value);
            state.Items[k].P = false;
            SyncReport.Count(Report.Received, SyncReport.KindOf(k));
            done.Add(path);
        }
        if (done.Count > 0) await host.Ui(() => { host.FilesChanged(p, done); return true; });
    }

    /// <summary>Content by fingerprint, from packs of other devices.</summary>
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

    /// <summary>Prepares for sending the packs with images that the own cloud folder does not have yet.</summary>
    private async Task PackAsync(string group, SyncState state, string? publicKey, Dictionary<string, Func<byte[]?>> blobs, byte[]? privateKey,
        Dictionary<string, Outgoing> output, CancellationToken ct)
    {
        var index = _published!.Blobs.TryGetValue(group, out var known) ? new Dictionary<string, BlobPlace>(known) : new();
        // A profile password was set or removed: its images are closed (or opened) anew.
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
            if (bytes == null) continue; // the file is nowhere yet, send it when it appears
            places.Add((hash, (int)pack.Length, bytes.Length));
            pack.Write(bytes);
            if (pack.Length >= PackSize) Close();
        }
        Close();
        output["b-" + group] = new(Bytes(index), publicKey);
        _newBlobs[group] = index;
    }

    private readonly Dictionary<string, Dictionary<string, BlobPlace>> _newBlobs = new();

    // ───────────────────────────── sending ─────────────────────────────

    /// <summary>The previous sending was interrupted: the manifest does not yet tell about what has already been written.</summary>
    private bool _unfinished;

    /// <summary>Sends changed files: data first, the manifest last, so that others do not see half.</summary>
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
        // History and tabs change on every page: they leave five minutes after a change (or at once with force) and do not ride
        // along with others. The first time, together with everything.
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
            // The image index has been sent: its packs are already in the cloud, after an interruption they will not go a second time.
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

    // ───────────────────────────── misc ─────────────────────────────

    private static bool IsWeb(TabState t) =>
        t.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private List<TabState>? TabsOf(string dev, string profileId)
    {
        lock (_remotes) return _remotes.TryGetValue(dev, out var r) && r.Tabs.TryGetValue(profileId, out var t) ? t.Tabs : null;
    }

    /// <summary>Tabs of this profile on other devices, as read by the last pass (without network). Fresh devices first.</summary>
    public List<DeviceTabs> OtherTabs(string profileId)
    {
        lock (_remotes)
            return _remotes.Where(r => r.Value.Tabs.ContainsKey(profileId)).OrderByDescending(r => r.Value.Manifest.Utc)
                .Select(r => new DeviceTabs { DeviceId = r.Key, Device = r.Value.Manifest.Name, Utc = r.Value.Manifest.Utc, Tabs = r.Value.Tabs[profileId].Tabs }).ToList();
    }

    /// <summary>Reads tabs of other devices where they changed.</summary>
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
            if (known) Report.TabsFrom.Add(remote.Manifest.Name); // the first time after start is not news
        }
    }

    /// <summary>Other devices ask to close tabs here. true: something was closed.</summary>
    private async Task<bool> CloseAskedTabsAsync(ProfileInfo p, List<TabState> open, byte[]? privateKey, CancellationToken ct)
    {
        var name = "q-" + p.Id;
        var closed = false;
        foreach (var (dev, remote) in _remotes)
        {
            if (!remote.Manifest.Files.TryGetValue(name, out var rev) || remote.Asked.GetValueOrDefault(p.Id) == rev) continue;
            if (await ReadRemoteAsync(dev, name, privateKey, ct) is not { } data) continue;
            var asked = Parse<Dictionary<string, List<TabRequest>>>(data).GetValueOrDefault(device) ?? [];
            // The tab went to another address: it is being used here, do not touch it.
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

    /// <summary>Extension data from another device (the freshest), for the first transfer.</summary>
    public async Task<byte[]?> ExtensionDataAsync(string profileId, string extensionId, CancellationToken ct = default)
    {
        var name = "x-" + profileId + "-" + extensionId;
        foreach (var (dev, _) in _remotes.Where(r => r.Value.Manifest.Files.ContainsKey(name)).OrderByDescending(r => r.Value.Manifest.Utc).ToList())
            if (await ReadRemoteAsync(dev, name, null, ct) is { } data) return data;
        return null;
    }

    /// <summary>Deletes this device's folder from the cloud (does not touch others).</summary>
    public async Task DeleteOwnAsync(CancellationToken ct = default)
    {
        foreach (var k in (await store.ListAsync(_root + device + "/", ct)).OrderByDescending(k => k.EndsWith("/manifest", StringComparison.Ordinal))) await store.DeleteAsync(k, ct);
        _published = NewPublished();
        WriteLocal("published.json", _published);
    }

    /// <summary>
    /// The user removes another device from sync: its folder is deleted from the cloud. The manifest goes last: interrupted, the device stays
    /// in the list and can be removed again. If it is alive, it notices the loss and sends its copy anew. Not during <see cref="RunAsync"/>.
    /// </summary>
    public async Task RemoveDeviceAsync(string id, CancellationToken ct = default)
    {
        if (id == device || !_remotes.ContainsKey(id)) return;
        foreach (var k in (await store.ListAsync(Path(id, ""), ct)).OrderBy(k => k.EndsWith("/manifest", StringComparison.Ordinal))) await store.DeleteAsync(k, ct);
        lock (_remotes) _remotes.Remove(id);
    }

    /// <summary>Connection check: write, read and delete a test file; the password by other devices' files.</summary>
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

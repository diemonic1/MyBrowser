using System.Security.Cryptography;

namespace MyBrowser.UnitTests;

/// <summary>
/// Рабочая папка профиля с паролем: интерфейс открывается раньше, чем она распакована, поэтому уйти, выйти или упасть можно в любой миг.
/// При любом порядке архив остаётся целым, а недораспакованная папка не запечатывается. Без EFS (protect).
/// </summary>
public class WorkFolderTests : IClassFixture<VaultTests.Keys>
{
    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(400);
    private readonly VaultTests.Keys _keys;
    private readonly ProfileInfo _p;
    private readonly string _vault;

    public WorkFolderTests(VaultTests.Keys keys)
    {
        _keys = keys;
        TestData.ClearStore();
        _p = new() { Crypto = keys.Crypto, CreatedUtc = Stamp };
        _vault = ProfileStore.WebVaultPath(_p.Id);
    }

    private WorkFolder Open(Task<bool>? previous = null, Action<string>? guard = null) =>
        WorkFolder.Open(_p, _keys.Private, previous, guard, protect: _ => { });

    /// <summary>Архив движка: много мелких файлов в разных папках, пустой и один больше предела памяти для одного файла.</summary>
    private Dictionary<string, byte[]> MakeVault(int small = 300, string? path = null)
    {
        var files = new Dictionary<string, byte[]> { ["EBWebView/Local State"] = "{}"u8.ToArray(), ["EBWebView/пусто"] = [] };
        for (var i = 0; i < small; i++) files[$"EBWebView/WV2Profile_main/d{i % 17}/s{i % 5}/{i}"] = RandomNumberGenerator.GetBytes(i * 37 % 9000);
        files["EBWebView/big"] = RandomNumberGenerator.GetBytes((16 << 20) + 12345);
        ProfileVault.WriteFiles(path ?? _vault, files, _keys.Public, Stamp);
        return files;
    }

    private static void Same(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (k, v) in expected) Assert.True(v.AsSpan().SequenceEqual(actual[k]), k);
    }

    private static string[] Folders() => Directory.Exists(ProfileStore.WebRoot) ? Directory.GetDirectories(ProfileStore.WebRoot) : [];

    [Fact]
    public async Task Туда_и_обратно_без_потерь_и_новое_сохраняется()
    {
        var files = MakeVault();
        var key = _keys.Private.ToArray();
        var work = WorkFolder.Open(_p, key, protect: _ => { });
        Array.Clear(key); // программа затирает свой ключ сразу, распаковка идёт со своей копией
        await work.Unpacked;
        Assert.False(File.Exists(Path.Combine(work.Path, ProfileVault.UnpackingMarker)));
        Assert.True(File.Exists(Path.Combine(work.Path, ProfileVault.OwnerFile)));
        TestData.WriteText(work.Path, "EBWebView/новое", "вход");
        files["EBWebView/новое"] = TestData.Bytes("вход");

        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
        Assert.Equal(Stamp, File.GetLastWriteTimeUtc(_vault));
        await work.SealAsync(Soon); // второй раз — ничего не портит
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(5, false)] // почти весь файл — случайный хвост
    [InlineData(300, true)]
    public async Task Полоска_распаковки_идёт_только_вперёд_и_доходит_до_конца(int small, bool big)
    {
        var files = new Dictionary<string, byte[]>();
        for (var i = 0; i < small; i++) files["f" + i] = RandomNumberGenerator.GetBytes(i * 211 % 60000);
        if (big) files["big"] = RandomNumberGenerator.GetBytes(20 << 20);
        ProfileVault.WriteFiles(_vault, files, _keys.Public, Stamp);
        var previous = new TaskCompletionSource<bool>();
        var work = Open(previous.Task);
        await Task.Delay(30);
        Assert.Null(work.Progress.Value); // ждёт прошлого запечатывания — показывать нечего
        previous.SetResult(true);
        var seen = new List<double>();
        while (!work.Unpacked.IsCompleted)
        {
            if (work.Progress.Value is { } v) seen.Add(v);
            await Task.Delay(1);
        }
        await work.Unpacked;
        Assert.Equal(1, work.Progress.Value);
        Assert.Equal(seen.Order(), seen);
        Assert.All(seen, v => Assert.InRange(v, 0, 1));
        await work.SealAsync(Soon);
    }

    [Fact]
    public void Полоска_учитывает_хвост_архива_и_незаписанное()
    {
        var p = new UnpackProgress();
        Assert.Null(p.Value);
        p.Start(1000);
        Assert.Equal(0, p.Value);
        p.Take(0);
        p.Take(0);
        p.ReadTo(500);
        Assert.Equal(0, p.Value); // прочитано, но не записано
        p.FileDone();
        Assert.Equal(0.25, p.Value!.Value, 3);
        p.Take(10_000_000); // большой файл впереди — назад не идёт
        Assert.Equal(0.25, p.Value!.Value, 3);
        p.ReadTo(1200);
        p.Wrote(10_000_000);
        p.FileDone();
        p.FileDone();
        Assert.Equal(1, p.Value!.Value, 3);
    }

    [Fact]
    public async Task Распаковка_сорвалась_полоска_до_конца_не_доходит()
    {
        MakeVault();
        var whole = File.ReadAllBytes(_vault);
        File.WriteAllBytes(_vault, whole[..(whole.Length / 2)]);
        var work = Open();
        await Assert.ThrowsAnyAsync<Exception>(() => work.Unpacked);
        Assert.True(work.Progress.Value is null or < 1);
    }

    [Fact]
    public async Task Архива_ещё_нет_профиль_открывается_пустым_и_запечатывается()
    {
        var work = Open();
        await work.Unpacked;
        TestData.WriteText(work.Path, "Cookies", "входы");
        await work.SealAsync(Soon);
        Assert.Equal(["Cookies"], ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.3)]
    [InlineData(0.95)]
    public async Task Обрезанный_архив_не_открывается_и_не_меняется(double part)
    {
        MakeVault();
        var whole = File.ReadAllBytes(_vault);
        await Broken(whole[..(int)(whole.Length * part)]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(2_000_000)]
    [InlineData(17_000_000)]
    public async Task Испорченный_архив_не_открывается_и_не_меняется(int at)
    {
        MakeVault();
        var spoiled = File.ReadAllBytes(_vault);
        spoiled[at] ^= 1;
        await Broken(spoiled);
    }

    private async Task Broken(byte[] vault)
    {
        File.WriteAllBytes(_vault, vault);
        var work = Open();
        await Assert.ThrowsAnyAsync<Exception>(() => work.Unpacked);
        Assert.False(work.Unpacked.IsCanceled); // это ошибка, а не уход из профиля: о ней надо сказать
        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Assert.True(vault.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
    }

    [Fact]
    public async Task Файл_не_записался_распаковка_срывается_целиком()
    {
        // «a» — и файл, и папка: одному из пишущих потоков достанется ошибка.
        var files = new Dictionary<string, byte[]> { ["a"] = [1] };
        for (var i = 0; i < 200; i++) files["a/" + i] = [2];
        ProfileVault.WriteFiles(_vault, files, _keys.Public, Stamp);
        var before = File.ReadAllBytes(_vault);
        var work = Open();
        await Assert.ThrowsAnyAsync<Exception>(() => work.Unpacked);
        Assert.False(work.Unpacked.IsCanceled);
        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
    }

    [Fact]
    public async Task Уход_в_любой_миг_распаковки_архив_не_портит()
    {
        var files = MakeVault(600);
        for (var i = 0; i < 25; i++)
        {
            var work = Open();
            await Task.Delay(i * 4);
            await work.SealAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(Folders());
        }
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
    }

    [Fact]
    public async Task Ушли_сразу_папка_удаляется_а_архив_тот_же()
    {
        MakeVault();
        var before = File.ReadAllBytes(_vault);
        WorkFolder? work = null;
        var opened = new TaskCompletionSource();
        work = Open(guard: _ => { opened.Task.Wait(); work!.Leave(); });
        opened.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.Unpacked);
        Assert.True(work.Unpacked.IsCanceled);
        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
    }

    [Fact]
    public async Task Новое_открытие_ждёт_запечатывания_прошлого()
    {
        MakeVault(20);
        var first = Open();
        await first.Unpacked;
        TestData.WriteText(first.Path, "EBWebView/новое", "вход");
        async Task<bool> SealFirst() { await Task.Delay(200); await first.SealAsync(Soon); return true; }
        var second = Open(SealFirst());
        await second.Unpacked;
        Assert.Equal("вход", File.ReadAllText(Path.Combine(second.Path, "EBWebView/новое")));
        // Ушли и из второго, и сразу открыли третий, не дожидаясь.
        async Task<bool> SealSecond() { await second.SealAsync(Soon); return true; }
        var third = Open(SealSecond());
        await third.SealAsync(Soon); // ушли раньше, чем закончился второй: ждёт его и ничего не пишет
        Assert.Empty(Folders());
        Assert.Equal("вход", TestData.Contains(ProfileVault.ReadFiles(_vault, _keys.Private)["EBWebView/новое"], "вход") ? "вход" : "");
    }

    [Fact]
    public async Task Прошлый_сеанс_не_запечатался_старая_копия_не_открывается()
    {
        MakeVault(5);
        var work = Open(Task.FromResult(false));
        await Assert.ThrowsAsync<PreviousSessionException>(() => work.Unpacked);
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task Движок_держит_папку_ничего_не_теряется_и_получается_со_второго_раза()
    {
        var files = MakeVault(5);
        var work = Open();
        await work.Unpacked;
        TestData.WriteText(work.Path, "EBWebView/новое", "вход");
        using (new FileStream(Path.Combine(work.Path, "EBWebView", "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => work.SealAsync(Soon));
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
        Assert.True(File.Exists(Path.Combine(work.Path, "EBWebView/новое")));
        await work.SealAsync(Soon);
        Assert.Contains("EBWebView/новое", ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task Страница_ещё_подключается_а_движка_и_lockfile_нет_папка_не_запечатывается()
    {
        var files = MakeVault(5);
        var work = Open();
        await work.Unpacked;
        using (EngineFolders.Open(work.Path + "\\")) // то же место, записанное иначе
        {
            Assert.False(File.Exists(Path.Combine(work.Path, "EBWebView", "lockfile")));
            await Assert.ThrowsAsync<IOException>(() => work.SealAsync(Soon));
            Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
            Assert.True(Directory.Exists(work.Path));
            TestData.WriteText(work.Path, "EBWebView/новое", "вход"); // движок всё-таки запустился и записал
        }
        await work.SealAsync(Soon);
        Assert.Contains("EBWebView/новое", ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task Падение_посреди_распаковки_папка_удаляется_архив_цел()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var files = MakeVault(5);
        // Как после падения: отметка и часть файлов, владелец мог быть уже записан.
        var half = Path.Combine(ProfileStore.WebRoot, "w-half");
        TestData.WriteText(half, ProfileVault.UnpackingMarker, "");
        TestData.WriteText(half, "EBWebView/Local State", "{}");
        TestData.WriteText(half, ProfileVault.OwnerFile, "{\"Id\":\"" + _p.Id + "\"}");
        Assert.Throws<InvalidOperationException>(() => ProfileVault.SealFolder(half, _vault, _keys.Public, Stamp));
        Assert.True(Directory.Exists(half));
        ProfileRecovery.SealOrphans();
        Assert.Empty(Folders());
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));

        // А целую папку спасают, и профиль открывается с неё.
        var work = Open();
        await work.Unpacked;
        Assert.False(work.Recovered);
        TestData.WriteText(work.Path, "EBWebView/новое", "вход");
        ProfileRecovery.SealOrphans();
        Assert.Empty(Folders());
        var again = Open();
        await again.Unpacked;
        Assert.True(again.Recovered);
        Assert.Equal("вход", File.ReadAllText(Path.Combine(again.Path, "EBWebView/новое")));
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
        await again.SealAsync(Soon);
        Assert.Contains("EBWebView/новое", ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
    }

    // ── Папка прошлого запуска, так и не запечатанная ──

    private string Leftover(string name, string text, DateTime? time = null, string? id = null)
    {
        var dir = Path.Combine(ProfileStore.WebRoot, name);
        TestData.WriteText(dir, "EBWebView/данные", text);
        TestData.WriteText(dir, ProfileVault.OwnerFile, "{\"Id\":\"" + (id ?? _p.Id) + "\"}");
        if (time is { } t) SetTime(dir, t, t);
        return dir;
    }

    private static void SetTime(string dir, DateTime created, DateTime written)
    {
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(f, written);
        Directory.SetCreationTimeUtc(dir, created);
    }

    private static FileStream Hold(string dir) =>
        new(Path.Combine(dir, "EBWebView", "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

    private string Data(string vault) => System.Text.Encoding.UTF8.GetString(ProfileVault.ReadFiles(vault, _keys.Private)["EBWebView/данные"]);

    private WorkFolder OpenSoon() => WorkFolder.Open(_p, _keys.Private, protect: _ => { }, leftoverWait: Soon);

    [Fact]
    public async Task Папка_прошлого_запуска_запечатывается_до_открытия_и_открывается_свежее()
    {
        MakeVault(5);
        Leftover("w-old", "свежее");
        var foreign = Leftover("w-foreign", "чужое", id: "другой");
        var work = OpenSoon();
        await work.Unpacked;
        Assert.True(work.Recovered);
        Assert.Equal("свежее", File.ReadAllText(Path.Combine(work.Path, "EBWebView/данные")));
        Assert.Equal(new[] { foreign, work.Path }.Order(), Folders().Order());
        await work.SealAsync(Soon);
        Assert.Equal("свежее", Data(_vault));
    }

    /// <summary>Сторож ждал, а тем временем программу запустили снова: его сеанс уже запечатан, а в новой рабочей папке идёт работа.</summary>
    [Fact]
    public async Task Сторож_не_берёт_папку_только_что_запущенной_программы()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        MakeVault(5);
        var mine = Leftover("w-mine", "прошлый сеанс");
        var known = ProfileRecovery.Leftovers(_p.Id);
        var (locked, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        string? fresh = null;
        var program = new Thread(() =>
        {
            using (ProfileRecovery.Lock(mine))
            {
                locked.Set();
                go.Wait();
                Directory.Delete(mine, true); // запечатала сама
                fresh = Leftover("w-fresh", "идёт сеанс");
            }
        });
        program.Start();
        locked.Wait();
        var guard = Task.Run(() => ProfileRecovery.SealThese(known, _p.Id, _keys.Public, Stamp, Soon));
        await Task.Delay(100);
        go.Set();
        Assert.Null(await guard);
        program.Join();
        Assert.Equal([fresh!], Folders());
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));

        ProfileRecovery.RunGuard(int.MaxValue, mine); // и целиком: его папки нет — делать нечего
        var late = Leftover("w-late", "прошлый сеанс", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        ProfileRecovery.RunGuard(int.MaxValue, late); // есть папка свежее — не его дело
        Assert.Equal(new[] { fresh!, late }.Order(), Folders().Order());
    }

    [Fact]
    public void Сторож_запечатывает_свою_папку_а_старую_рядом_не_оставляет_поверх_неё()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Leftover("w-old", "старое", time);
        ProfileRecovery.RunGuard(int.MaxValue, Leftover("w-mine", "свежее", time.AddHours(1)));
        Assert.Empty(Folders());
        Assert.Equal("свежее", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
    }

    [Fact]
    public async Task Папку_прошлого_запуска_держит_движок_профиль_не_открывается_и_запуск_её_не_трогает()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        MakeVault(5);
        var before = File.ReadAllBytes(_vault);
        var old = Leftover("w-old", "свежее");
        using (Hold(old))
        {
            ProfileRecovery.SealOrphans(Soon); // движок не вышел: раньше папку запечатывали недописанной
            Assert.Equal([old], Folders());
            Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
            Assert.True(ProfileRecovery.HasLeftovers(_p.Id));
            await Assert.ThrowsAsync<PreviousSessionException>(() => OpenSoon().Unpacked);
            Assert.Equal([old], Folders());
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
        }
        var work = OpenSoon();
        await work.Unpacked;
        Assert.False(ProfileRecovery.HasLeftovers("нет такого"));
        Assert.Equal("свежее", File.ReadAllText(Path.Combine(work.Path, "EBWebView/данные")));
        await work.SealAsync(Soon);
    }

    [Theory]
    [InlineData("w-a", "w-b")]
    [InlineData("w-b", "w-a")]
    public void Из_двух_папок_побеждает_свежая_а_не_последняя_по_имени(string fresh, string old)
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var now = DateTime.UtcNow;
        Leftover(old, "старое", now.AddHours(-3));
        Leftover(fresh, "свежее", now.AddHours(-1));
        ProfileRecovery.SealOrphans(Soon);
        Assert.Empty(Folders());
        Assert.Equal("свежее", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
        Assert.Empty(Directory.GetFiles(ProfileStore.WebRoot, "*.old.vault"));
    }

    [Fact]
    public void Порядок_папок_не_ясен_обе_сохраняются()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var now = DateTime.UtcNow;
        var a = Leftover("w-a", "первая");
        SetTime(a, now.AddHours(-3), now.AddHours(-1)); // создана раньше, а писали в неё позже
        var b = Leftover("w-b", "вторая");
        SetTime(b, now.AddHours(-2), now.AddHours(-2));
        ProfileRecovery.SealOrphans(Soon);
        Assert.Empty(Folders());
        Assert.Equal("вторая", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
        Assert.Equal("первая", Data(ProfileStore.OldCopyPath(_p.Id, "w-a")));
        ProfileStore.DeleteAll(_p);
        Assert.Empty(Directory.GetFiles(ProfileStore.WebRoot, "*.vault"));
    }

    [Fact]
    public void Свежую_папку_держит_движок_старую_тоже_не_трогают()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var now = DateTime.UtcNow;
        var old = Leftover("w-z", "старое", now.AddHours(-3));
        var fresh = Leftover("w-a", "свежее", now.AddHours(-1));
        using (Hold(fresh)) ProfileRecovery.SealOrphans(Soon);
        Assert.Equal([fresh, old], Folders().Order());
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
        SetTime(fresh, now.AddHours(-1), now.AddHours(-1));
        ProfileRecovery.SealOrphans(Soon);
        Assert.Equal("свежее", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
    }

    [Fact]
    public async Task Ушли_при_открытии_спасённой_копии_она_остаётся()
    {
        MakeVault(5);
        var saved = MakeVault(7, ProfileStore.RecoveryVaultPath(_p.Id));
        WorkFolder? work = null;
        var opened = new TaskCompletionSource();
        work = Open(guard: _ => { opened.Task.Wait(); work!.Leave(); });
        opened.SetResult();
        await work.SealAsync(Soon);
        Same(saved, ProfileVault.ReadFiles(ProfileStore.RecoveryVaultPath(_p.Id), _keys.Private));
        var again = Open();
        await again.Unpacked;
        await again.SealAsync(Soon);
        Same(saved, ProfileVault.ReadFiles(_vault, _keys.Private));
    }

    [Fact]
    public void Ошибки_профиля_с_паролем_не_попадают_в_общий_журнал()
    {
        var log = Path.Combine(Store.Dir, "errors.log");
        string General() => File.Exists(log) ? File.ReadAllText(log) : "";
        VaultFiles Files() => VaultFiles.Open(new() { Crypto = _keys.Crypto, CreatedUtc = Stamp }, _keys.Private);
        var (a, b) = (Files(), Files());
        try
        {
            PrivateJournal.Opened(a);
            Assert.True(ErrorReports.Paused);
            Journal.Log(new Exception("секрет-1"));
            // Из «a» ушли, открыт профиль без пароля, а движок «a» ещё закрывается.
            PrivateJournal.Closing(a);
            PrivateJournal.Opened(null);
            Assert.True(ErrorReports.Paused);
            Journal.Log(new Exception("секрет-2"));
            // Открыли другой профиль с паролем: подробности «a» в нём не остаются.
            PrivateJournal.Opened(b);
            Journal.Log(new Exception("секрет-3"));
            PrivateJournal.Closed(a);
            Journal.Log(new Exception("секрет-4"));
            Assert.Contains("секрет-1", a.ReadText("errors.log"));
            Assert.Contains("секрет-2", a.ReadText("errors.log"));
            Assert.Contains("System.Exception", b.ReadText("errors.log"));
            Assert.DoesNotContain("секрет-3", b.ReadText("errors.log"));
            Assert.Contains("секрет-4", b.ReadText("errors.log"));
            PrivateJournal.LogGeneral("Не запечатался", new IOException("C:\\секрет-5"));
            PrivateJournal.Closing(b);
            PrivateJournal.Closed(b);
            Assert.False(ErrorReports.Paused);
            Assert.DoesNotContain("секрет", General());
            Assert.Contains("Не запечатался: IOException", General());
            Journal.Log(new Exception("обычная"));
            Assert.Contains("обычная", General());
        }
        finally
        {
            PrivateJournal.Closed(a);
            PrivateJournal.Closed(b);
            PrivateJournal.Opened(null);
            a.Discard();
            b.Discard();
        }
    }
}

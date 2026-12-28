namespace MyBrowser.UnitTests;

/// <summary>
/// Профили с паролем, открытые вкладками в окнах другого профиля: их может быть несколько сразу, каждый переходит к окну и обратно, а оборваться
/// всё может в любой точке. Рабочая папка у профиля одна, и ничего из записанного не пропадает.
/// </summary>
public class OpenedVaultTests : IClassFixture<VaultTests.Keys>, IDisposable
{
    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private const string New = "EBWebView/новое";
    private readonly VaultTests.Keys _keys;
    private readonly ProfileInfo _a, _b;
    private readonly List<string> _guarded = new();

    public OpenedVaultTests(VaultTests.Keys keys)
    {
        _keys = keys;
        TestData.ClearStore();
        (_a, _b) = (Profile(), Profile());
        Store.SaveChecked(new AppConfig { Profiles = { new ProfileInfo { Id = "default", IsDefault = true }, _a, _b } });
        ProfileSealing.StartGuard = dir => { lock (_guarded) _guarded.Add(dir); };
        ProfileSealing.Protect = _ => { };
        ProfileSealing.EngineWait = TimeSpan.FromMilliseconds(300);
    }

    public void Dispose()
    {
        foreach (var v in OpenedVault.All) ProfileSealing.Start(v, Task.CompletedTask);
        foreach (var id in ProfileSealing.PendingIds) ProfileSealing.WaitAsync(id).Wait();
        ProfileSealing.StartGuard = ProfileRecovery.StartGuard;
        ProfileSealing.Protect = null;
        ProfileSealing.EngineWait = TimeSpan.FromSeconds(30);
    }

    private ProfileInfo Profile()
    {
        var p = new ProfileInfo { Crypto = _keys.Crypto, CreatedUtc = Stamp };
        ProfileVault.WriteFiles(ProfileStore.WebVaultPath(p.Id), new Dictionary<string, byte[]> { ["EBWebView/старое"] = TestData.Bytes(p.Id) }, _keys.Public, Stamp);
        return p;
    }

    private async Task<OpenedVault> Open(ProfileInfo p, bool unpacked = true)
    {
        var files = await ProfileSealing.OpenFilesAsync(p, _keys.Private);
        var vault = OpenedVault.Open(p, files!, _keys.Private);
        if (unpacked) await vault.Work.Unpacked;
        return vault;
    }

    private Dictionary<string, byte[]> Archive(ProfileInfo p) => ProfileVault.ReadFiles(ProfileStore.WebVaultPath(p.Id), _keys.Private);
    private static string[] Folders() => Directory.GetDirectories(ProfileStore.WebRoot);

    [Fact]
    public async Task Два_профиля_открыты_сразу_и_каждый_запечатывается_в_свой_архив()
    {
        var (a, b) = (await Open(_a), await Open(_b));
        Assert.Equal(2, _guarded.Distinct().Count()); // у каждой папки свой сторож
        Assert.Equal(2, OpenedVault.All.Count);
        foreach (var v in new[] { a, b })
        {
            TestData.WriteText(v.Work.Path, New, "вход " + v.Profile.Id);
            v.Files.WriteText("history.txt", "история " + v.Profile.Id);
            ProfileSealing.Start(v, Task.CompletedTask);
        }
        Assert.Empty(OpenedVault.All);
        // Так ждёт выход из программы.
        foreach (var id in ProfileSealing.PendingIds) Assert.True(await ProfileSealing.WaitAsync(id));
        Assert.Empty(Folders());
        foreach (var p in new[] { _a, _b })
        {
            Assert.True(TestData.Contains(Archive(p)[New], "вход " + p.Id));
            Assert.True(TestData.Contains(Archive(p)["EBWebView/старое"], p.Id));
            Assert.True(TestData.Contains(ProfileVault.ReadFiles(ProfileStore.DataVaultPath(p.Id), _keys.Private)["history.txt"], "история " + p.Id));
        }
    }

    [Fact]
    public async Task Пока_профиль_расшифрован_второй_раз_он_не_открывается()
    {
        var a = await Open(_a);
        TestData.WriteText(a.Work.Path, New, "вход");
        Assert.Null(await ProfileSealing.OpenFilesAsync(_a, _keys.Private));
        Assert.Throws<InvalidOperationException>(() => OpenedVault.Open(_a, a.Files, _keys.Private));
        Assert.Single(Folders()); // отказ не завёл вторую папку и не тронул первую
        Assert.True(File.Exists(Path.Combine(a.Work.Path, New)));
        ProfileSealing.Start(a, Task.CompletedTask);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    [Fact]
    public async Task Запечатывает_кто_то_один_и_ключ_затирается()
    {
        var a = await Open(_a);
        var copy = a.CopyKey()!;
        Assert.Equal(_keys.Private, copy);
        Array.Clear(copy); // копия — отдельная
        Assert.Equal(_keys.Private, a.CopyKey());
        TestData.WriteText(a.Work.Path, New, "вход");
        var engine = new TaskCompletionSource();
        ProfileSealing.Start(a, engine.Task);
        Assert.Null(a.CopyKey());
        ProfileSealing.Start(a, Task.CompletedTask); // второй раз — выход программы: ждать движок всё равно надо
        await Task.Delay(100);
        Assert.True(ProfileSealing.IsBusy(_a));
        Assert.Single(Folders());
        engine.SetResult();
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    [Fact]
    public async Task Открыли_снова_пока_запечатывается_видны_последние_данные()
    {
        var first = await Open(_a);
        TestData.WriteText(first.Work.Path, New, "вход");
        first.Files.WriteText("history.txt", "история");
        ProfileSealing.Start(first, Task.Delay(200));
        var second = await Open(_a);
        Assert.NotEqual(first.Work.Path, second.Work.Path);
        Assert.Equal("вход", File.ReadAllText(Path.Combine(second.Work.Path, New)));
        Assert.Equal("история", second.Files.ReadText("history.txt"));
        Assert.Single(Folders());
    }

    [Fact]
    public async Task Закрыли_посреди_распаковки_архив_прежний()
    {
        var before = File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id));
        ProfileSealing.Start(await Open(_a, unpacked: false), Task.CompletedTask);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Empty(Folders());
        Assert.Equal(before, File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id)));
    }

    [Fact]
    public async Task Архив_повреждён_профиль_не_открывается_а_архив_не_меняется()
    {
        var path = ProfileStore.WebVaultPath(_a.Id);
        var bad = File.ReadAllBytes(path)[..300]; // в конце файла — случайный хвост, его обрезка данных не касается
        File.WriteAllBytes(path, bad);
        var a = await Open(_a, unpacked: false);
        await Assert.ThrowsAnyAsync<Exception>(() => a.Work.Unpacked);
        ProfileSealing.Start(a, Task.CompletedTask);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Empty(Folders());
        Assert.Equal(bad, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Один_не_запечатался_другому_это_не_мешает_и_данные_целы()
    {
        var (a, b) = (await Open(_a), await Open(_b));
        TestData.WriteText(a.Work.Path, New, "вход a");
        TestData.WriteText(b.Work.Path, New, "вход b");
        var before = File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id));
        using (new FileStream(Path.Combine(a.Work.Path, "EBWebView", "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            ProfileSealing.Start(a, Task.CompletedTask);
            ProfileSealing.Start(b, Task.CompletedTask);
            Assert.True(await ProfileSealing.WaitAsync(_b.Id));
            Assert.False(await ProfileSealing.WaitAsync(_a.Id));
            Assert.True(ProfileSealing.SealFailed(_a.Id));
            Assert.Equal(before, File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id)));
        }
        Assert.Contains(New, Archive(_b).Keys);
        // Движок отпустил папку: перед новым открытием она запечатывается, открывается свежее.
        var again = await Open(_a);
        Assert.Equal("вход a", File.ReadAllText(Path.Combine(again.Work.Path, New)));
        Assert.False(ProfileSealing.SealFailed(_a.Id));
    }

    [Fact]
    public async Task Страница_подключалась_дольше_ожидания_папка_запечатывается_сама_когда_это_кончится()
    {
        var a = await Open(_a);
        var before = File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id));
        using (EngineFolders.Open(a.Work.Path))
        {
            ProfileSealing.Start(a, Task.CompletedTask); // процесса движка нет — ждать будто бы нечего
            Assert.False(await ProfileSealing.WaitAsync(_a.Id));
            Assert.Equal(before, File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id)));
            await Assert.ThrowsAsync<PreviousSessionException>(() => // и открыть старую копию нельзя
                WorkFolder.Open(_a, _keys.Private, ProfileSealing.WaitAsync(_a.Id), protect: _ => { }).Unpacked);
            TestData.WriteText(a.Work.Path, New, "вход");
        }
        for (var i = 0; i < 100 && ProfileSealing.SealFailed(_a.Id); i++) await Task.Delay(50);
        Assert.True(await ProfileSealing.EnsureAsync(_a));
        Assert.DoesNotContain(a.Work.Path, Folders());
        Assert.Contains(New, Archive(_a).Keys);
    }

    /// <summary>Так закрывается вкладка: сломался любой шаг — последняя вкладка всё равно уходит, и профиль запечатывается.</summary>
    [Fact]
    public async Task Ошибка_при_закрытии_вкладки_не_оставляет_профиль_расшифрованным()
    {
        var a = await Open(_a);
        TestData.WriteText(a.Work.Path, New, "вход");
        var (users, tab, closed) = (new SessionUsers(), new object(), false);
        users.Enter(tab);
        Steps.Each(
            () => throw new InvalidOperationException("полоса вкладок"),
            () => closed = true,
            () => throw new ArgumentException("страница"),
            () => { if (users.Leave(tab)) ProfileSealing.Start(a, Task.CompletedTask); });
        Assert.True(closed);
        Assert.False(OpenedVault.IsOpen(_a.Id));
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    /// <summary>Своё окно профиля держит его наравне с вкладками: сначала окно, потом последняя вкладка в чужом окне — и только тогда он запечатывается.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Окно_и_вкладки_держат_профиль_вместе_запечатывается_он_один_раз_с_последним(bool windowFirst)
    {
        var a = await Open(_a);
        TestData.WriteText(a.Work.Path, New, "вход");
        var (users, window, inside, outside) = (new SessionUsers(), new object(), new object(), new object());
        foreach (var user in new[] { window, inside, outside }) users.Enter(user);
        var ends = 0;
        void Leave(object user)
        {
            if (!users.Leave(user)) return;
            ends++;
            ProfileSealing.Start(a, Task.CompletedTask);
        }
        // Так закрывается окно: его вкладки, потом оно само; сломалась разметка — это не мешает.
        void CloseWindow() => Steps.Each(() => throw new InvalidOperationException("панели"), () => Leave(inside), () => Leave(window));
        Action[] steps = windowFirst ? [CloseWindow, () => Leave(outside)] : [() => Leave(outside), CloseWindow];
        steps[0]();
        Assert.True(OpenedVault.IsOpen(_a.Id));
        steps[1]();
        CloseWindow(); // закрытие пришло второй раз
        Assert.Equal(1, ends);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    /// <summary>Движок упал при открытом окне: оно переходит к следующему владельцу раньше, чем уходит от прежнего, и та же рабочая папка не запечатывается под ним.</summary>
    [Fact]
    public async Task Окно_переходит_после_падения_движка_профиль_остаётся_открытым()
    {
        var a = await Open(_a);
        var (dead, next, window, tab) = (new SessionUsers(), new SessionUsers(), new object(), new object());
        dead.Enter(window);
        dead.Enter(tab);
        OpenedVault? held = null, moved = a; // папку забрал следующий: прежний, кончаясь, её не запечатывает
        void Left(SessionUsers users, object user, OpenedVault? vault) { if (users.Leave(user) && vault != null) ProfileSealing.Start(vault, Task.CompletedTask); }
        next.Enter(window);
        Left(dead, tab, held);
        Left(dead, window, held);
        Assert.True(OpenedVault.IsOpen(_a.Id));
        Assert.False(next.IsEmpty); // пустое окно, без вкладок, тоже держит
        TestData.WriteText(a.Work.Path, New, "вход после падения");
        Left(next, window, moved);
        Assert.False(OpenedVault.IsOpen(_a.Id));
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.True(TestData.Contains(Archive(_a)[New], "вход после падения"));
    }

    [Fact]
    public async Task Зависшая_работа_не_держит_дольше_предела_а_её_ошибка_не_мешает()
    {
        Assert.False(await Steps.WithinAsync(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(50)));
        Assert.True(await Steps.WithinAsync(Task.CompletedTask, TimeSpan.FromSeconds(5)));
        Assert.True(await Steps.WithinAsync(Task.FromException(new IOException()), TimeSpan.FromSeconds(5)));
    }

    /// <summary>Где оборвался сеанс (выключили питание): распаковка, работа, запись нового архива, удаление запечатанной папки.</summary>
    public enum Cut { Unpacking, Working, WritingArchive, Deleting }

    private string CutAt(ProfileInfo p, Cut cut)
    {
        var dir = Path.Combine(ProfileStore.WebRoot, ProfileStore.WorkPrefix + p.Id);
        TestData.WriteText(dir, "EBWebView/старое", p.Id);
        if (cut == Cut.Unpacking) { TestData.WriteText(dir, ProfileVault.UnpackingMarker, ""); return dir; }
        TestData.WriteText(dir, ProfileVault.OwnerFile, "{\"Id\":\"" + p.Id + "\"}");
        TestData.WriteText(dir, New, "вход " + p.Id);
        if (cut == Cut.WritingArchive) File.WriteAllText(ProfileStore.WebVaultPath(p.Id) + ".tmp", "половина архива");
        if (cut != Cut.Deleting) return dir;
        ProfileVault.SealFolder(dir, ProfileStore.WebVaultPath(p.Id), _keys.Public, Stamp, deleteAfter: false);
        TestData.WriteText(dir, ProfileVault.SealedMarker, "");
        File.Delete(Path.Combine(dir, New)); // удалили только часть: запечатать такое — потерять вход
        return dir;
    }

    public static TheoryData<Cut, Cut> Cuts()
    {
        var data = new TheoryData<Cut, Cut>();
        foreach (var a in Enum.GetValues<Cut>()) foreach (var b in Enum.GetValues<Cut>()) data.Add(a, b);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cuts))]
    public async Task Питание_выключили_при_двух_открытых_профилях_следующий_запуск_спасает_оба(Cut first, Cut second)
    {
        CutAt(_a, first);
        CutAt(_b, second);
        ProfileRecovery.SealOrphans(TimeSpan.FromMilliseconds(300));
        Assert.Empty(Folders()); // расшифрованного не осталось
        Assert.Empty(Directory.GetFiles(ProfileStore.WebRoot, "*.tmp"));
        foreach (var (p, cut) in new[] { (_a, first), (_b, second) })
        {
            var vault = await Open(p);
            Assert.Equal(p.Id, File.ReadAllText(Path.Combine(vault.Work.Path, "EBWebView/старое")));
            // Посреди распаковки нового ещё не было; во всех остальных случаях вход, сделанный перед обрывом, на месте.
            Assert.Equal(cut != Cut.Unpacking, File.Exists(Path.Combine(vault.Work.Path, New)));
            if (cut != Cut.Unpacking) Assert.Equal("вход " + p.Id, File.ReadAllText(Path.Combine(vault.Work.Path, New)));
            Assert.Equal(cut is Cut.Working or Cut.WritingArchive, vault.TellRecovered());
            Assert.False(vault.TellRecovered()); // об этом говорят один раз, кто бы его ни держал
        }
    }

    [Fact]
    public void Ошибки_при_вкладках_профиля_с_паролем_не_попадают_в_общий_журнал_и_в_чужие_файлы()
    {
        var (a, b) = (VaultFiles.Open(_a, _keys.Private), VaultFiles.Open(_b, _keys.Private));
        var log = Path.Combine(Store.Dir, "errors.log");
        try
        {
            PrivateJournal.Opened(null); // окно — профиля без пароля
            PrivateJournal.OpenedInTab(a);
            Assert.True(ErrorReports.Paused);
            Journal.Log(new Exception("секрет-1"));
            Assert.Contains("секрет-1", a.ReadText("errors.log"));
            PrivateJournal.OpenedInTab(b); // открыли вкладку и второго: чья ошибка, уже не узнать
            Journal.Log(new Exception("секрет-2"));
            PrivateJournal.Closing(b);
            Journal.Log(new Exception("секрет-3"));
            PrivateJournal.Closed(b);
            PrivateJournal.Opened(a); // первого сделали основным
            Journal.Log(new Exception("секрет-4"));
            Assert.Contains("секрет-4", a.ReadText("errors.log"));
            foreach (var hidden in new[] { "секрет-2", "секрет-3" }) Assert.DoesNotContain(hidden, a.ReadText("errors.log") + b.ReadText("errors.log"));
            PrivateJournal.Closing(a);
            PrivateJournal.Closed(a);
            Assert.False(ErrorReports.Paused); // второй раз в списке он не остался
            Assert.DoesNotContain("секрет", File.Exists(log) ? File.ReadAllText(log) : "");
        }
        finally
        {
            foreach (var f in new[] { a, b }) { PrivateJournal.Closed(f); f.Discard(); }
            PrivateJournal.Opened(null);
        }
    }

    [Fact]
    public void Звук_сайта_во_вкладке_профиля_с_паролем_в_общие_настройки_не_пишется()
    {
        var files = VaultFiles.Open(_a, _keys.Private);
        List<string> shared = ["тихий.рф"];
        var saves = 0;
        ProfilePageStore Store(PageOwnerKind kind, ProfileInfo p) => new(kind, p, files, new BrowsingHistory(), null, () => shared, () => saves++);
        var tab = Store(PageOwnerKind.OtherProfile, _a);
        Assert.True(tab.SetMuted("секрет.рф", true));
        Assert.True(tab.IsMuted("секрет.рф") && tab.IsMuted("тихий.рф"));
        Assert.True(tab.SetMuted("тихий.рф", false));
        Assert.False(tab.IsMuted("тихий.рф"));
        Assert.Equal(["тихий.рф"], shared);
        Assert.Equal(0, saves);
        files.Discard();
    }
}

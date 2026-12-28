namespace MyBrowser.UnitTests;

/// <summary>
/// Установка и снятие пароля, прерванные на любом шаге: после следующего запуска данные целы и открываются, лишних копий нет;
/// есть сомнение — открытая копия остаётся.
/// </summary>
public class PasswordChangeTests : IClassFixture<VaultTests.Keys>, IDisposable
{
    private sealed class Crash : Exception;

    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly VaultTests.Keys _keys;
    private readonly AppConfig _config = new();
    private readonly ProfileInfo _p = new() { Id = "p1", Name = "Работа", CreatedUtc = Stamp };
    private string Dir => ProfileStore.ProfileDir(_p.Id);
    private string Web => ProfileStore.PlainWebDir(_p);
    private string DataVault => ProfileStore.DataVaultPath(_p.Id);
    private string WebVault => ProfileStore.WebVaultPath(_p.Id);
    private string MarkFile => Path.Combine(ProfileStore.WebRoot, "p1.change.json");

    public PasswordChangeTests(VaultTests.Keys keys)
    {
        _keys = keys;
        TestData.ClearStore();
        Store.LoadProblem = null; // могла остаться от проверок испорченных настроек
        _config.Profiles.RemoveAll(p => p.Id == "p1");
        _config.Profiles.Add(_p);
        TestData.WriteText(Dir, "profile.json", "{\"a\":1}");
        TestData.WriteText(Dir, "icons/s.png", "значок");
        TestData.WriteText(Dir, "avatar.png", "лицо");
        TestData.WriteText(Web, "EBWebView/Default/Cookies", "входы");
        Store.SaveChecked(_config);
    }

    public void Dispose()
    {
        PasswordChange.Checkpoint = null;
        Store.LoadProblem = null;
    }

    private void Set()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        _p.Crypto = _keys.Crypto;
        Store.SaveChecked(_config);
        PasswordChange.Checkpoint?.Invoke("настройки");
        PasswordChange.Finish(_p);
    }

    private void Remove()
    {
        PasswordChange.Unseal(_p, _keys.Private);
        _p.Crypto = null;
        Store.SaveChecked(_config);
        PasswordChange.Checkpoint?.Invoke("настройки");
        PasswordChange.Finish(_p);
    }

    [Fact]
    public void Фоновая_страница_зависла_при_запуске_пароль_не_задаётся_и_данные_не_тронуты()
    {
        // Профиль перестали ждать, но WebView2 ещё может запустить в его папке движок: открытые входы появились бы там после шифрования.
        using (EngineFolders.Open(Web))
            Assert.Throws<IOException>(() => PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero));
        Assert.True(File.Exists(Path.Combine(Web, "EBWebView", "Default", "Cookies")));
        Assert.True(File.Exists(Path.Combine(Dir, "profile.json")));
        Assert.False(File.Exists(DataVault));
        Set();
        AssertSealed();
    }

    /// <summary>Программа упала на шаге <paramref name="step"/> (считая с нуля); false — столько шагов нет.</summary>
    private static bool CrashAt(int step, Action change)
    {
        var n = 0;
        PasswordChange.Checkpoint = _ => { if (n++ == step) throw new Crash(); };
        try { change(); return false; }
        catch (Crash) { return true; }
        finally { PasswordChange.Checkpoint = null; }
    }

    /// <summary>Следующий запуск программы: профиль — такой, как записан в настройках.</summary>
    private ProfileInfo Restart()
    {
        PasswordChange.SettleAll();
        return Store.Load().Profiles.Single(p => p.Id == "p1");
    }

    private void AssertSealed()
    {
        var data = ProfileVault.ReadFiles(DataVault, _keys.Private);
        Assert.Equal(["icons/s.png", "profile.json"], data.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("значок", Encoding.UTF8.GetString(data["icons/s.png"]));
        Assert.Equal("входы", Encoding.UTF8.GetString(ProfileVault.ReadFiles(WebVault, _keys.Private)["EBWebView/Default/Cookies"]));
    }

    private void AssertOpen()
    {
        Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(Dir, "profile.json")));
        Assert.Equal("значок", File.ReadAllText(Path.Combine(Dir, "icons", "s.png")));
        Assert.Equal("входы", File.ReadAllText(Path.Combine(Web, "EBWebView", "Default", "Cookies")));
    }

    private void AssertNoOpen()
    {
        Assert.Equal(["avatar.png", "data.vault"], Directory.GetFiles(Dir, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(ProfileStore.WebRoot, "p1")));
    }

    private void AssertClean(ProfileInfo p)
    {
        if (p.HasPassword) { AssertSealed(); AssertNoOpen(); }
        else
        {
            AssertOpen();
            Assert.False(File.Exists(DataVault) || File.Exists(WebVault));
        }
        Assert.False(File.Exists(MarkFile));
        Assert.Equal("лицо", File.ReadAllText(Path.Combine(Dir, "avatar.png")));
    }

    [Fact]
    public void Туда_и_обратно()
    {
        Set();
        AssertClean(Restart());
        Assert.True(_p.HasPassword);
        Remove();
        AssertClean(Restart());
        Assert.False(_p.HasPassword);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Упала_на_любом_шаге_запуск_доводит_или_откатывает(bool sets)
    {
        var results = new HashSet<bool>();
        var steps = 0;
        for (; ; steps++)
        {
            TestData.ClearStore();
            _p.Crypto = null;
            TestData.WriteText(Dir, "profile.json", "{\"a\":1}");
            TestData.WriteText(Dir, "icons/s.png", "значок");
            TestData.WriteText(Dir, "avatar.png", "лицо");
            TestData.WriteText(Web, "EBWebView/Default/Cookies", "входы");
            Store.SaveChecked(_config);
            if (!sets) Set();
            if (!CrashAt(steps, sets ? Set : Remove)) break;
            var p = Restart();
            AssertClean(p);
            results.Add(p.HasPassword);
        }
        Assert.True(steps > 8, "шагов: " + steps);
        Assert.Equal(2, results.Count); // были и откаты, и доведённые до конца
    }

    [Fact]
    public void Архив_битый_открытая_копия_остаётся()
    {
        foreach (var vault in new[] { DataVault, WebVault })
        {
            Assert.True(CrashAt(0, () =>
            {
                PasswordChange.Checkpoint = null;
                PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
                _p.Crypto = _keys.Crypto;
                Store.SaveChecked(_config);
                throw new Crash();
            }));
            var bytes = File.ReadAllBytes(vault);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(vault, bytes);
            Restart();
            if (vault == DataVault) Assert.True(File.Exists(Path.Combine(Dir, "profile.json")));
            else Assert.True(File.Exists(Path.Combine(Web, "EBWebView", "Default", "Cookies")));
            Assert.True(File.Exists(MarkFile));

            TestData.ClearStore();
            _p.Crypto = null;
            TestData.WriteText(Dir, "profile.json", "{\"a\":1}");
            TestData.WriteText(Web, "EBWebView/Default/Cookies", "входы");
            Store.SaveChecked(_config);
        }
    }

    [Fact]
    public void Открытое_новее_архива_или_без_отметки_остаётся()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        _p.Crypto = _keys.Crypto;
        Store.SaveChecked(_config);
        File.SetLastWriteTimeUtc(Path.Combine(Dir, "profile.json"), DateTime.UtcNow.AddMinutes(5));
        File.SetLastWriteTimeUtc(Path.Combine(Web, "EBWebView", "Default", "Cookies"), DateTime.UtcNow.AddMinutes(5));
        Restart();
        AssertOpen();
        File.Delete(MarkFile);
        Restart();
        AssertOpen();
        AssertSealed();
    }

    [Fact]
    public void Занятый_файл_убирается_при_следующем_запуске_даже_если_профилем_уже_пользовались()
    {
        using (new FileStream(Path.Combine(Dir, "icons", "s.png"), FileMode.Open, FileAccess.Read, FileShare.Read)) Set();
        Assert.True(File.Exists(Path.Combine(Dir, "icons", "s.png")));
        Assert.True(PasswordChange.IsUnfinished("p1"));
        // Профиль открыли с паролем, он переписал архив — и не раз.
        for (var i = 0; i < 3; i++)
        {
            var files = VaultFiles.Open(_p, _keys.Private);
            files.Write("новое", [(byte)i]);
            Assert.True(files.Close());
        }
        Restart();
        AssertNoOpen();
        Assert.False(File.Exists(MarkFile));
        Assert.Equal([2], ProfileVault.ReadFiles(DataVault, _keys.Private)["новое"]);
    }

    [Fact]
    public void Настройки_вернулись_к_старым_ничего_не_удаляется()
    {
        using (new FileStream(Path.Combine(Dir, "icons", "s.png"), FileMode.Open, FileAccess.Read, FileShare.Read)) Set();
        _p.Crypto = null; // config.json из старой копии: пароля как будто нет
        Store.SaveChecked(_config);
        Restart();
        AssertSealed();
        Assert.True(File.Exists(MarkFile));
    }

    [Fact]
    public void Настройки_из_резервной_копии_ничего_не_трогаем()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(Store.Dir, "config.json"), "{");
        PasswordChange.SettleAll();
        AssertOpen();
        AssertSealed();
        PasswordChange.SettleAll(); // второй раз Store.Load говорит уже Ok
        AssertSealed();
    }

    [Fact]
    public void Без_места_для_последнего_сеанса_пароль_не_снимается()
    {
        Set();
        var files = VaultFiles.Open(_p, _keys.Private);
        files.Write("новое", [1]);
        using (new FileStream(DataVault, FileMode.Open, FileAccess.Read, FileShare.Read)) // записать архив нельзя
        {
            Assert.False(files.Close());
            Assert.True(VaultFiles.HasPending);
            Assert.Throws<IOException>(() => PasswordChange.Unseal(_p, _keys.Private));
            Assert.True(VaultFiles.HasPending);
        }
        VaultFiles.FlushPending();
        Assert.False(VaultFiles.HasPending);
        PasswordChange.Settle(_p);
        AssertNoOpen();
        Assert.Equal([1], ProfileVault.ReadFiles(DataVault, _keys.Private)["новое"]);
    }

    [Fact]
    public void Отметка_уходит_с_профилем_и_не_выдаёт_имён_файлов()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        Assert.DoesNotContain("s.png", File.ReadAllText(MarkFile));
        Assert.Equal(Stamp, File.GetLastWriteTimeUtc(MarkFile));
        ProfileStore.DeleteAll(_p);
        Assert.Empty(Directory.GetFileSystemEntries(ProfileStore.WebRoot));
    }

    [Fact]
    public void Удалённый_профиль_с_занятым_файлом_доудаляет_следующий_запуск()
    {
        var cookies = Path.Combine(Web, "EBWebView", "Default", "Cookies");
        using (File.Open(cookies, FileMode.Open, FileAccess.Read, FileShare.None)) ProfileStore.DeleteAll(_p);
        Assert.True(File.Exists(cookies));
        Assert.False(Directory.Exists(Dir));

        // Настройки ещё помнят профиль — он вернулся: не трогать, отметку снять.
        File.Copy(Path.Combine(ProfileStore.WebRoot, "p1.deleted"), Path.Combine(ProfileStore.WebRoot, "p2.deleted"));
        TestData.WriteText(ProfileStore.ProfileDir("p2"), "profile.json", "{}");
        _config.Profiles.Remove(_p);
        _config.Profiles.Add(new ProfileInfo { Id = "p2" });
        Store.SaveChecked(_config);
        PasswordChange.SettleAll();
        Assert.Empty(Directory.GetFileSystemEntries(ProfileStore.WebRoot));
        Assert.True(File.Exists(Path.Combine(ProfileStore.ProfileDir("p2"), "profile.json")));
        ProfileStore.DeleteAll(new ProfileInfo { Id = "p2" });
    }

    [Fact]
    public void Папку_профиля_без_отметки_об_удалении_запуск_не_трогает()
    {
        _config.Profiles.Remove(_p);
        Store.SaveChecked(_config);
        PasswordChange.SettleAll();
        AssertOpen();
    }

    [Fact]
    public void Доудаление_не_верит_настройкам_из_резервной_копии()
    {
        File.WriteAllText(Path.Combine(ProfileStore.WebRoot, "p1.deleted"), "");
        _config.Profiles.Remove(_p);
        Store.SaveChecked(_config);
        Store.SaveChecked(_config);
        File.WriteAllText(Path.Combine(Store.Dir, "config.json"), "{битый");
        PasswordChange.SettleAll();
        AssertOpen();
    }

    [Fact]
    public void Удалили_профиль_чью_папку_ещё_открывает_движок_доудаляет_следующий_запуск()
    {
        var mark = Path.Combine(ProfileStore.WebRoot, "p1.deleted");
        using (EngineFolders.Open(Web)) ProfileStore.DeleteAll(_p);
        Assert.True(File.Exists(mark));
        Assert.False(Directory.Exists(Dir));
        // Зависший движок всё-таки запустился и создал папку заново.
        TestData.WriteText(Web, "Local State", "{}");
        _config.Profiles.Remove(_p);
        Store.SaveChecked(_config);
        PasswordChange.SettleAll();
        Assert.Empty(Directory.GetFileSystemEntries(ProfileStore.WebRoot));
    }

    [Fact]
    public void Профиль_вернулся_после_удаления_при_открывавшейся_папке_его_данные_целы()
    {
        using (EngineFolders.Open(Web)) ProfileStore.DeleteAll(_p);
        TestData.WriteText(Web, "Local State", "{}");
        TestData.WriteText(Dir, "profile.json", "{}");
        Store.SaveChecked(_config); // «Оставить»: профиль снова в списке
        PasswordChange.SettleAll();
        Assert.True(File.Exists(Path.Combine(Web, "Local State")));
        Assert.True(File.Exists(Path.Combine(Dir, "profile.json")));
        Assert.False(File.Exists(Path.Combine(ProfileStore.WebRoot, "p1.deleted")));
    }

    [Fact]
    public void Открывают_папку_другого_профиля_отметка_не_задерживается()
    {
        using (EngineFolders.Open(ProfileStore.PlainWebDir(new ProfileInfo { Id = "p11" }))) ProfileStore.DeleteAll(_p);
        Assert.False(File.Exists(Path.Combine(ProfileStore.WebRoot, "p1.deleted")));
    }
}

using System.Security.Cryptography;

namespace MyBrowser.UnitTests;

/// <summary>Профиль с паролем: на диске только шифр, без пароля и с испорченным файлом данные не открываются.</summary>
public class VaultTests : IClassFixture<VaultTests.Keys>
{
    /// <summary>Одна пара ключей на все проверки: её создание и проверка пароля нарочно долгие.</summary>
    public sealed class Keys
    {
        public readonly ProfileCrypto Crypto;
        public readonly byte[] Private;
        public byte[] Public => Convert.FromBase64String(Crypto.PublicKey);
        public Keys() => (Crypto, Private) = ProfileVault.Create("пароль");
    }

    private readonly Keys _keys;
    public VaultTests(Keys keys) => _keys = keys;
    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private ProfileInfo Profile() => new() { Crypto = _keys.Crypto, CreatedUtc = Stamp };

    [Fact]
    public void Открывается_только_верным_паролем()
    {
        Assert.Equal(_keys.Private, ProfileVault.Unlock(_keys.Crypto, "пароль"));
        Assert.Null(ProfileVault.Unlock(_keys.Crypto, "Пароль"));
    }

    [Fact]
    public void Смена_пароля_не_меняет_ключи_данных()
    {
        var crypto = new ProfileCrypto { PublicKey = _keys.Crypto.PublicKey };
        ProfileVault.Rewrap(crypto, _keys.Private, "новый");
        Assert.Equal(_keys.Private, ProfileVault.Unlock(crypto, "новый"));
        Assert.Null(ProfileVault.Unlock(crypto, "пароль"));
    }

    [Fact]
    public void Данные_профиля_на_диске_зашифрованы_и_читаются_снова()
    {
        var p = Profile();
        var files = VaultFiles.Open(p, _keys.Private);
        files.WriteText("bookmarks.json", "секретная закладка");
        files.WriteText("лишний", "x");
        files.Delete("лишний");
        Assert.True(files.Close());

        var path = ProfileStore.DataVaultPath(p.Id);
        var raw = File.ReadAllBytes(path);
        Assert.False(TestData.Contains(raw, "секретная закладка") || TestData.Contains(raw, "bookmarks.json"));
        Assert.Equal(0, raw.Length % (256 * 1024)); // по размеру не видно, сколько внутри данных
        Assert.Equal(Stamp, File.GetLastWriteTimeUtc(path)); // а по дате — когда им пользовались

        var again = VaultFiles.Open(p, _keys.Private);
        Assert.Equal("секретная закладка", again.ReadText("bookmarks.json"));
        Assert.Equal(["bookmarks.json"], again.List(""));
        again.Discard();
    }

    [Fact]
    public void Чужим_ключом_не_открывается()
    {
        using var other = RSA.Create(3072);
        var data = ProfileVault.SealBytes([1, 2, 3], _keys.Public);
        Assert.Equal([1, 2, 3], ProfileVault.OpenBytes(data, _keys.Private));
        Assert.ThrowsAny<Exception>(() => ProfileVault.OpenBytes(data, other.ExportPkcs8PrivateKey()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData((1 << 20) - 1)]
    [InlineData(1 << 20)]
    [InlineData((1 << 20) + 1)]
    [InlineData(3 * (1 << 20) + 12345)]
    public void Любой_размер_данных_шифруется_без_потерь(int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        Assert.True(data.AsSpan().SequenceEqual(ProfileVault.OpenBytes(ProfileVault.SealBytes(data, _keys.Public), _keys.Private)));
    }

    [Fact]
    public void Обрезанный_или_подправленный_файл_не_принимается()
    {
        var data = ProfileVault.SealBytes(RandomNumberGenerator.GetBytes(2_500_000), _keys.Public);
        ProfileVault.OpenBytes(data, _keys.Private);
        Assert.ThrowsAny<Exception>(() => ProfileVault.OpenBytes(data[..(1 << 21)], _keys.Private));
        Assert.ThrowsAny<Exception>(() => ProfileVault.OpenBytes(data[..^500_000], _keys.Private));
        var spoiled = (byte[])data.Clone();
        spoiled[1_500_000] ^= 1;
        Assert.ThrowsAny<Exception>(() => ProfileVault.OpenBytes(spoiled, _keys.Private));
    }

    [Fact]
    public void Папка_движка_запечатывается_без_кэша_и_удаляется()
    {
        var folder = Path.Combine(TestData.NewFolder(), "w-test");
        TestData.WriteText(folder, "EBWebView/Default/Cookies", "входы");
        TestData.WriteText(folder, "EBWebView/Default/Cache/1", "кэш");
        TestData.WriteText(folder, ProfileVault.OwnerFile, "{}");
        var vault = Path.Combine(TestData.NewFolder(), "p.vault");
        ProfileVault.SealFolder(folder, vault, _keys.Public, Stamp);
        ProfileVault.Verify(vault, _keys.Private);
        var files = ProfileVault.ReadFiles(vault, _keys.Private);
        Assert.Equal(["EBWebView/Default/Cookies"], files.Keys);
        Assert.Equal("входы", Encoding.UTF8.GetString(files.Values.Single()));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(folder)!));
    }

    [Fact]
    public void Не_прочитался_файл_прежний_vault_и_папка_целы()
    {
        var folder = Path.Combine(TestData.NewFolder(), "w-test");
        TestData.WriteText(folder, "Cookies", "входы");
        var vault = Path.Combine(TestData.NewFolder(), "p.vault");
        ProfileVault.WriteFiles(vault, new Dictionary<string, byte[]> { ["a"] = [1] }, _keys.Public, Stamp);
        using (new FileStream(Path.Combine(folder, "Cookies"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => ProfileVault.SealFolder(folder, vault, _keys.Public, Stamp));
        Assert.Equal(["a"], ProfileVault.ReadFiles(vault, _keys.Private).Keys);
        Assert.True(File.Exists(Path.Combine(folder, "Cookies")));
    }

    [Fact]
    public void Журнал_внутри_профиля_не_растёт_бесконечно()
    {
        var files = VaultFiles.Open(Profile(), _keys.Private);
        for (var i = 0; i < 100; i++) files.AppendLog("errors.log", $"строка {i}\n", 400);
        var log = files.ReadText("errors.log")!;
        Assert.InRange(log.Length, 100, 400);
        Assert.StartsWith("строка ", log);
        Assert.EndsWith("строка 99\n", log);
        files.Discard();
    }
}

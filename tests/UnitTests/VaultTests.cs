using System.Security.Cryptography;

namespace MyBrowser.UnitTests;

/// <summary>Password-protected profile: only cipher on disk, the data does not open without the password or with a corrupted file.</summary>
public class VaultTests : IClassFixture<VaultTests.Keys>
{
    /// <summary>One key pair for all tests: creating it and checking the password are slow on purpose.</summary>
    public sealed class Keys
    {
        public readonly ProfileCrypto Crypto;
        public readonly byte[] Private;
        public byte[] Public => Convert.FromBase64String(Crypto.PublicKey);
        public Keys() => (Crypto, Private) = ProfileVault.Create("pässword");
    }

    private readonly Keys _keys;
    public VaultTests(Keys keys) => _keys = keys;
    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private ProfileInfo Profile() => new() { Crypto = _keys.Crypto, CreatedUtc = Stamp };

    [Fact]
    public void Opens_only_with_the_right_password()
    {
        Assert.Equal(_keys.Private, ProfileVault.Unlock(_keys.Crypto, "pässword"));
        Assert.Null(ProfileVault.Unlock(_keys.Crypto, "Pässword"));
    }

    [Fact]
    public void Changing_the_password_does_not_change_the_data_keys()
    {
        var crypto = new ProfileCrypto { PublicKey = _keys.Crypto.PublicKey };
        ProfileVault.Rewrap(crypto, _keys.Private, "néw");
        Assert.Equal(_keys.Private, ProfileVault.Unlock(crypto, "néw"));
        Assert.Null(ProfileVault.Unlock(crypto, "pässword"));
    }

    [Fact]
    public void Profile_data_on_disk_is_encrypted_and_read_again()
    {
        var p = Profile();
        var files = VaultFiles.Open(p, _keys.Private);
        files.WriteText("bookmarks.json", "secret bookmark");
        files.WriteText("extra", "x");
        files.Delete("extra");
        Assert.True(files.Close());

        var path = ProfileStore.DataVaultPath(p.Id);
        var raw = File.ReadAllBytes(path);
        Assert.False(TestData.Contains(raw, "secret bookmark") || TestData.Contains(raw, "bookmarks.json"));
        Assert.Equal(0, raw.Length % (256 * 1024)); // the size does not show how much data is inside
        Assert.Equal(Stamp, File.GetLastWriteTimeUtc(path)); // and the date does not show when it was used

        var again = VaultFiles.Open(p, _keys.Private);
        Assert.Equal("secret bookmark", again.ReadText("bookmarks.json"));
        Assert.Equal(["bookmarks.json"], again.List(""));
        again.Discard();
    }

    [Fact]
    public void Foreign_key_does_not_open()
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
    public void Any_data_size_is_encrypted_without_losses(int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        Assert.True(data.AsSpan().SequenceEqual(ProfileVault.OpenBytes(ProfileVault.SealBytes(data, _keys.Public), _keys.Private)));
    }

    [Fact]
    public void Truncated_or_tampered_file_is_not_accepted()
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
    public void Engine_folder_is_sealed_without_the_cache_and_deleted()
    {
        var folder = Path.Combine(TestData.NewFolder(), "w-test");
        TestData.WriteText(folder, "EBWebView/Default/Cookies", "logins");
        TestData.WriteText(folder, "EBWebView/Default/Cache/1", "cache");
        TestData.WriteText(folder, ProfileVault.OwnerFile, "{}");
        var vault = Path.Combine(TestData.NewFolder(), "p.vault");
        ProfileVault.SealFolder(folder, vault, _keys.Public, Stamp);
        ProfileVault.Verify(vault, _keys.Private);
        var files = ProfileVault.ReadFiles(vault, _keys.Private);
        Assert.Equal(["EBWebView/Default/Cookies"], files.Keys);
        Assert.Equal("logins", Encoding.UTF8.GetString(files.Values.Single()));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(folder)!));
    }

    [Fact]
    public void A_file_was_not_read_and_the_former_vault_and_folder_are_intact()
    {
        var folder = Path.Combine(TestData.NewFolder(), "w-test");
        TestData.WriteText(folder, "Cookies", "logins");
        var vault = Path.Combine(TestData.NewFolder(), "p.vault");
        ProfileVault.WriteFiles(vault, new Dictionary<string, byte[]> { ["a"] = [1] }, _keys.Public, Stamp);
        using (new FileStream(Path.Combine(folder, "Cookies"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => ProfileVault.SealFolder(folder, vault, _keys.Public, Stamp));
        Assert.Equal(["a"], ProfileVault.ReadFiles(vault, _keys.Private).Keys);
        Assert.True(File.Exists(Path.Combine(folder, "Cookies")));
    }

    [Fact]
    public void Log_inside_the_profile_does_not_grow_endlessly()
    {
        var files = VaultFiles.Open(Profile(), _keys.Private);
        for (var i = 0; i < 100; i++) files.AppendLog("errors.log", $"line {i}\n", 400);
        var log = files.ReadText("errors.log")!;
        Assert.InRange(log.Length, 100, 400);
        Assert.StartsWith("line ", log);
        Assert.EndsWith("line 99\n", log);
        files.Discard();
    }
}

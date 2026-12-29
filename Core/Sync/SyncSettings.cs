using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>
/// Sync settings of this device (sync\settings.json in the data folder): where to connect and what to encrypt with.
/// They are not synced themselves. The secret key and the sync password are encrypted by Windows (DPAPI), on another computer
/// and for another user they do not read.
/// </summary>
public sealed class SyncSettings
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "https://s3.cloud.ru";
    public string Region { get; set; } = "ru-central-1";
    /// <summary>Only Cloud.ru has it: the first half of the access key. Empty for other S3.</summary>
    public string TenantId { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Folder { get; set; } = "mybrowser";
    public string KeyId { get; set; } = "";
    public string? SecretProtected { get; set; }
    public string? PasswordProtected { get; set; }
    /// <summary>Name of this device's folder in the cloud.</summary>
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    /// <summary>The data is bound to this computer: after being moved in an archive to another, that one gets its own device.</summary>
    public string? MachineCheck { get; set; }

    [JsonIgnore] public string Secret { get => Unprotect(SecretProtected) ?? ""; set => SecretProtected = value.Length == 0 ? null : Protect(value); }
    [JsonIgnore] public string Password { get => Unprotect(PasswordProtected) ?? ""; set => PasswordProtected = value.Length == 0 ? null : Protect(value); }

    [JsonIgnore] public string AccessKey => TenantId.Trim().Length == 0 || KeyId.Contains(':') ? KeyId.Trim() : TenantId.Trim() + ":" + KeyId.Trim();

    public static string Dir => Path.Combine(Store.Dir, "sync");
    private const string FileName = "settings.json";

    public static SyncSettings Load()
    {
        var s = new FolderFiles(Dir).ReadJson<SyncSettings>(FileName, SyncProfile.Json) ?? new SyncSettings();
        if (s.DeviceId.Length > 0 && Unprotect(s.MachineCheck) == s.DeviceId) return s;
        // A new device (or the data came from another computer): its own folder in the cloud and keys anew.
        s.DeviceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        s.DeviceName = Environment.MachineName;
        s.MachineCheck = Protect(s.DeviceId);
        s.Enabled = false;
        (s.SecretProtected, s.PasswordProtected) = (null, null);
        return s;
    }

    public void Save() => new FolderFiles(Dir).WriteChecked(FileName, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(this, SyncProfile.Json));

    /// <summary>What is missing for connecting (null: all is there).</summary>
    public string? Problem()
    {
        if (!Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https") return L.T("sync.settings_errors.address");
        if (Region.Trim().Length == 0) return L.T("sync.settings_errors.region");
        if (Bucket.Trim().Length == 0) return L.T("sync.settings_errors.bucket");
        if (KeyId.Trim().Length == 0) return L.T("sync.settings_errors.key_id");
        if (Secret.Length == 0) return L.T("sync.settings_errors.key_secret");
        if (Password.Length < 8) return L.T("sync.settings_errors.password");
        return null;
    }

    public S3Client CreateStore() => new(Endpoint.Trim(), Region.Trim(), Bucket.Trim(), AccessKey, Secret.Trim(), onRequest: RequestStats.Current.Count);
    public byte[] DeriveKey() => SyncCrypto.DeriveKey(Password, Bucket.Trim(), Folder.Trim().Trim('/'));

    private static string Protect(string text) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));

    private static string? Unprotect(string? text)
    {
        if (text == null) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), null, DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}

/// <summary>Storage in memory: used to count how much data will go to the cloud before the first sending.</summary>
public sealed class MemoryStore : IObjectStore
{
    public Dictionary<string, byte[]> Files { get; } = new();

    public Task<ObjectResult> GetAsync(string key, string? etag = null, CancellationToken ct = default) => Task.FromResult(new ObjectResult(Files.GetValueOrDefault(key), null));
    public Task PutAsync(string key, byte[] data, CancellationToken ct = default) { Files[key] = data; return Task.CompletedTask; }
    public Task DeleteAsync(string key, CancellationToken ct = default) { Files.Remove(key); return Task.CompletedTask; }
    public Task<List<string>> ListAsync(string prefix, CancellationToken ct = default) => Task.FromResult(Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList());
}

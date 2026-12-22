using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace MyBrowser;

/// <summary>Пароль синхронизации не подходит к файлам в облаке.</summary>
public sealed class SyncPasswordException() : Exception("Пароль синхронизации не подходит к данным в облаке. Введите тот же пароль, что на другом устройстве.");

/// <summary>
/// Шифрование файлов синхронизации. Хранилище видит только шифр: AES-256-GCM, ключ — из пароля синхронизации
/// (PBKDF2-SHA256, 600 000 повторов). «Соль» считается из бакета и папки, поэтому общего для устройств файла с ней нет.
/// Файл: «MBS1» + nonce(12) + tag(16) + шифр от gzip. Имя файла входит в проверку — подменить один файл другим нельзя.
/// </summary>
public static class SyncCrypto
{
    private static readonly byte[] Magic = "MBS1"u8.ToArray();
    private const int Iterations = 600_000;

    /// <summary>Ключ из пароля (долго — не в потоке интерфейса).</summary>
    public static byte[] DeriveKey(string password, string bucket, string folder)
    {
        var salt = SHA256.HashData(Encoding.UTF8.GetBytes("MyBrowser.Sync|1|" + bucket + "|" + folder));
        return Rfc2898DeriveBytes.Pbkdf2(password.Normalize(NormalizationForm.FormKC), salt, Iterations, HashAlgorithmName.SHA256, 32);
    }

    public static byte[] Seal(byte[] key, string name, byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, true)) gz.Write(data);
        var plain = ms.ToArray();
        var result = new byte[Magic.Length + 12 + 16 + plain.Length];
        Magic.CopyTo(result, 0);
        var nonce = result.AsSpan(4, 12);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plain, result.AsSpan(32), result.AsSpan(16, 16), Encoding.UTF8.GetBytes(name));
        return result;
    }

    public static byte[] Open(byte[] key, string name, byte[] file)
    {
        if (file.Length < 32 || !file.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("Это не файл синхронизации MyBrowser: " + name);
        var plain = new byte[file.Length - 32];
        using (var gcm = new AesGcm(key, 16))
        {
            try { gcm.Decrypt(file.AsSpan(4, 12), file.AsSpan(32), file.AsSpan(16, 16), plain, Encoding.UTF8.GetBytes(name)); }
            catch (AuthenticationTagMismatchException) { throw new SyncPasswordException(); }
        }
        using var gz = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Отпечаток содержимого: короткая строка, одинаковая у одинаковых данных.</summary>
    public static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()[..40];
}

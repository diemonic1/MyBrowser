using System.Security.Cryptography;
using System.Text.Json;

namespace MyBrowser.Next;

/// <summary>
/// Профили с паролем (как в MainWindow.Profiles WPF-версии): пока профиль открыт, его движок работает в рабочей папке
/// <c>Profiles\w-*</c>; при уходе из профиля папка запечатывается в зашифрованный файл, при входе — распаковывается.
/// Падение программы закрывает сторож (<see cref="ProfileRecovery"/>).
/// </summary>
public static class ProfileSealing
{
    /// <summary>Запечатывание профилей, из которых ушли (id → задача).</summary>
    private static readonly Dictionary<string, Task> Sealing = new();

    /// <summary>Папки, которые не удалось запечатать (id → папка): в них свежие данные, перед новым открытием запечатывание повторяется.</summary>
    private static readonly Dictionary<string, string> Failed = new();

    public static bool IsBusy(ProfileInfo p) => Sealing.TryGetValue(p.Id, out var t) && !t.IsCompleted;

    public static bool SealFailed(string id)
    {
        lock (Failed) return Failed.ContainsKey(id);
    }

    public static IEnumerable<string> PendingIds => Sealing.Keys.ToList();

    /// <summary>Запечатывает рабочую папку профиля в фоне (открытым ключом — пароль не нужен).</summary>
    public static void Start(ProfileInfo p, string work)
    {
        var task = Task.Run(() =>
        {
            try
            {
                Seal(p, work);
                OpenTrace.Step("прежний профиль запечатан (в фоне)");
            }
            catch
            {
                lock (Failed) Failed[p.Id] = work;
                throw;
            }
        });
        Sealing[p.Id] = task;
        task.ContinueWith(t => { if (t.Exception != null) Journal.Log(t.Exception); }, TaskScheduler.Default);
    }

    private static void Seal(ProfileInfo p, string work)
    {
        using var lk = ProfileRecovery.Lock(work);
        if (Directory.Exists(work))
            ProfileVault.SealFolder(work, ProfileStore.WebVaultPath(p.Id), Convert.FromBase64String(p.Crypto!.PublicKey), p.CreatedUtc);
    }

    /// <summary>Ждёт запечатывания профиля; false — не запечаталось (рабочая папка осталась).</summary>
    public static async Task<bool> WaitAsync(string id)
    {
        var ok = true;
        if (Sealing.TryGetValue(id, out var task))
        {
            try { await task; } catch { ok = false; /* ошибка уже в журнале */ }
            Sealing.Remove(id);
        }
        lock (Failed) if (ok && Failed.ContainsKey(id)) ok = false;
        return ok;
    }

    /// <summary>Ждёт запечатывания; если прошлое не удалось — пробует ещё раз. false — открывать или переделывать профиль сейчас нельзя.</summary>
    public static async Task<bool> EnsureAsync(ProfileInfo p)
    {
        if (await WaitAsync(p.Id)) return true;
        string? work;
        lock (Failed) Failed.TryGetValue(p.Id, out work);
        if (work == null) return false;
        // Файл обычно держит ещё не закрывшийся процесс движка — несколько попыток с паузой.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await Task.Run(() => Seal(p, work));
                lock (Failed) Failed.Remove(p.Id);
                return true;
            }
            catch (Exception ex)
            {
                if (attempt == 3) { Journal.Log(ex); return false; }
                await Task.Delay(2000 * attempt);
            }
        }
        return false;
    }

    /// <summary>Распаковывает профиль в новую рабочую папку и открывает его зашифрованные файлы; null — не получилось.</summary>
    public static async Task<(VaultFiles Files, string Work, bool Recovered)?> UnsealAsync(ProfileInfo p, byte[] key)
    {
        var work = Path.Combine(ProfileStore.WebRoot, ProfileStore.WorkPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        VaultFiles? files = null;
        var recovered = false;
        try
        {
            await Task.Run(() =>
            {
                var main = ProfileStore.WebVaultPath(p.Id);
                var recovery = ProfileStore.RecoveryVaultPath(p.Id);
                var source = File.Exists(recovery) ? recovery : main;
                if (File.Exists(source))
                {
                    var stats = ProfileVault.UnsealFolder(source, work, key);
                    OpenTrace.Step($"движок распакован: файлов {stats.Files} (до 64 КБ — {stats.Small}), {stats.Bytes / 1048576.0:0.0} МБ, из них запись на диск {stats.Disk.ElapsedMilliseconds} мс");
                    OpenTrace.Step("в архиве: " + stats.Top());
                }
                else ProfileVault.PrepareWorkFolder(work);
                File.WriteAllText(Path.Combine(work, ProfileVault.OwnerFile), JsonSerializer.Serialize(new { Id = p.Id }));
                if (source == recovery)
                {
                    // Свежая копия после падения становится основной.
                    File.Move(recovery, main, overwrite: true);
                    ProfileVault.Restamp(main, p.CreatedUtc);
                    recovered = true;
                }
                files = VaultFiles.Open(p, key);
                OpenTrace.Step("data.vault прочитан");
            });
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await ProfileVault.DeleteFolderAsync(work);
            return null;
        }
        return (files!, work, recovered);
    }
}

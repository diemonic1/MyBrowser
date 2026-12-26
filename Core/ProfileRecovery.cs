using System.Diagnostics;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Защита данных профиля с паролем при падении программы. Пока профиль открыт, его браузерный движок работает в рабочей
/// папке. Если программа завершилась не штатно, папку запечатывает в recovery.vault сторож (отдельный процесс
/// «MyBrowser.exe --guard»), а если не успел (выключили питание) — следующий запуск, до всего остального.
/// При следующем входе в профиль recovery.vault становится основной копией — данные сеанса не теряются.
/// </summary>
public static class ProfileRecovery
{
    /// <summary>Запечатывать одну папку может только один процесс (сторож или запуск).</summary>
    public static IDisposable Lock(string work)
    {
        var m = new Mutex(false, @"Local\MyBrowser.Seal." + Path.GetFileName(work));
        try { m.WaitOne(); } catch (AbandonedMutexException) { /* прежний владелец упал — мьютекс наш */ }
        return new Releaser(m);
    }

    private sealed class Releaser(Mutex m) : IDisposable
    {
        public void Dispose() { try { m.ReleaseMutex(); } catch { /* не наш */ } m.Dispose(); }
    }

    public static void StartGuard(string work)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            Process.Start(new ProcessStartInfo(exe)
            {
                ArgumentList = { "--guard", Environment.ProcessId.ToString(), work },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Сторож: ждёт, пока программа завершится; осталась рабочая папка — запечатывает её.</summary>
    public static void RunGuard(int pid, string work)
    {
        Process? main = null;
        try { main = Process.GetProcessById(pid); } catch { /* уже завершилась */ }
        while (Directory.Exists(work))
        {
            if (main == null || main.WaitForExit(1000)) break;
        }
        if (!Directory.Exists(work)) return;
        // Программа завершилась, а папка осталась: штатный выход её бы запечатал. Ждём, пока движок отпустит файлы.
        if (main != null)
        {
            // Штатный выход мог как раз запечатывать её — даём ему закончить.
            Thread.Sleep(1500);
            if (!Directory.Exists(work)) return;
        }
        SealOrphan(work);
    }

    /// <summary>
    /// Запуск программы: запечатать рабочие папки, оставшиеся после падения, и доудалить уже запечатанные
    /// (с приставкой ProfileVault.SealedPrefix — их не запечатывают снова). Может ждать движок до минуты на папку.
    /// </summary>
    public static void SealOrphans()
    {
        try
        {
            if (!Directory.Exists(ProfileStore.WebRoot)) return;
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileStore.WorkPrefix + "*")) SealOrphan(dir);
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileVault.SealedPrefix + "*")) ProfileVault.DeleteFolder(dir);
            foreach (var f in Directory.GetFiles(ProfileStore.WebRoot, "*.vault.tmp"))
                try { File.Delete(f); } catch (Exception ex) { Journal.Log(ex); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>То же в фоне — чтобы не держать поток интерфейса.</summary>
    public static Task SealOrphansAsync() => Task.Run(SealOrphans);

    private static void SealOrphan(string work)
    {
        try
        {
            using var lk = Lock(work);
            if (!Directory.Exists(work)) return;
            // Папку уже запечатали, но не успели удалить: это остаток, запечатать его — затереть настоящие данные.
            if (File.Exists(Path.Combine(work, ProfileVault.SealedMarker))) { ProfileVault.DeleteFolder(work); return; }
            // Программа упала посреди распаковки: в папке не все данные, а новых нет — движок в ней ещё не запускали. Архив целый.
            if (File.Exists(Path.Combine(work, ProfileVault.UnpackingMarker))) { ProfileVault.DeleteSealed(work); return; }
            DataTransfer.WaitForBrowserExit(Path.Combine(work, "EBWebView", "lockfile"), TimeSpan.FromSeconds(60));
            string? id = null;
            try
            {
                var owner = Path.Combine(work, ProfileVault.OwnerFile);
                if (File.Exists(owner)) id = JsonDocument.Parse(File.ReadAllText(owner)).RootElement.GetProperty("Id").GetString();
            }
            catch { /* маркер испорчен */ }
            // Настройки не прочитались целиком (испорчены или пропали) — не знаем, чей это профиль: папку не трогаем.
            var config = Store.Load(out var state);
            var profile = config.Profiles.FirstOrDefault(p => p.Id == id && p.HasPassword);
            if (profile == null)
            {
                if (state is (StoreState.Ok or StoreState.FromBackup) && id != null && config.Profiles.Count > 0)
                    ProfileVault.DeleteFolder(work); // профиль удалили или сняли пароль
                else Journal.Log(new InvalidOperationException("Рабочая папка профиля оставлена как есть (не ясно, чья): " + work));
                return;
            }
            ProfileVault.SealFolder(work, ProfileStore.RecoveryVaultPath(profile.Id),
                Convert.FromBase64String(profile.Crypto!.PublicKey), profile.CreatedUtc);
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Рабочая папка профиля не запечаталась", ex); }
    }
}

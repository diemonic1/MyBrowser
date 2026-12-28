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
        SealOrphan(work, EngineWait, [], guard: true);
    }

    /// <summary>
    /// Запуск программы: запечатать рабочие папки, оставшиеся после падения, и доудалить уже запечатанные
    /// (с приставкой ProfileVault.SealedPrefix — их не запечатывают снова). Может ждать движок до минуты на профиль.
    /// </summary>
    public static void SealOrphans() => SealOrphans(EngineWait);

    private static readonly TimeSpan EngineWait = TimeSpan.FromSeconds(60);

    internal static void SealOrphans(TimeSpan engineWait)
    {
        try
        {
            if (!Directory.Exists(ProfileStore.WebRoot)) return;
            var held = new HashSet<string>(); // профили, чью папку движок не отпустил: второй раз столько же не ждём
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileStore.WorkPrefix + "*")) SealOrphan(dir, engineWait, held);
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileVault.SealedPrefix + "*")) ProfileVault.DeleteFolder(dir);
            foreach (var f in Directory.GetFiles(ProfileStore.WebRoot, "*.vault.tmp"))
                try { File.Delete(f); } catch (Exception ex) { Journal.Log(ex); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>То же в фоне — чтобы не держать поток интерфейса.</summary>
    public static Task SealOrphansAsync() => Task.Run(SealOrphans);

    /// <param name="guard">Зовёт сторож: программу могли уже запустить снова, поэтому трогает он только сеанс своей папки, если новее нет.</param>
    private static void SealOrphan(string work, TimeSpan engineWait, HashSet<string> held, bool guard = false)
    {
        try
        {
            using (Lock(work))
            {
                if (!Directory.Exists(work)) return;
                // Папку уже запечатали, но не успели удалить: это остаток, запечатать его — затереть настоящие данные.
                if (File.Exists(Path.Combine(work, ProfileVault.SealedMarker))) { ProfileVault.DeleteFolder(work); return; }
                // Программа упала посреди распаковки: в папке не все данные, а новых нет — движок в ней ещё не запускали. Архив целый.
                if (File.Exists(Path.Combine(work, ProfileVault.UnpackingMarker))) { ProfileVault.DeleteSealed(work); return; }
            }
            var id = OwnerOf(work);
            // Настройки не прочитались целиком (испорчены или пропали) — не знаем, чей это профиль: папку не трогаем.
            var config = Store.Load(out var state);
            var profile = config.Profiles.FirstOrDefault(p => p.Id == id && p.HasPassword);
            if (profile == null)
            {
                if (state is (StoreState.Ok or StoreState.FromBackup) && id != null && config.Profiles.Count > 0)
                    using (Lock(work)) ProfileVault.DeleteFolder(work); // профиль удалили или сняли пароль
                else Journal.Log(new InvalidOperationException("Рабочая папка профиля оставлена как есть (не ясно, чья): " + work));
                return;
            }
            if (guard)
            {
                // Список папок — один раз и до ожидания: потом в нём оказалась бы рабочая папка только что запущенной программы. Более старые
                // сеансы берутся вместе со своей папкой: оставить их одних — в другой раз они легли бы поверх неё.
                var left = Leftovers(profile.Id);
                if (left.Count > 0 && SamePath(left[0], work)) SealThese(left, profile.Id, Convert.FromBase64String(profile.Crypto!.PublicKey), profile.CreatedUtc, engineWait);
                return;
            }
            if (held.Contains(profile.Id)) return;
            if (!SealLeftovers(profile.Id, Convert.FromBase64String(profile.Crypto!.PublicKey), profile.CreatedUtc, engineWait)) held.Add(profile.Id);
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Рабочая папка профиля не запечаталась", ex); }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string? OwnerOf(string work)
    {
        try
        {
            var owner = Path.Combine(work, ProfileVault.OwnerFile);
            return File.Exists(owner) ? JsonDocument.Parse(File.ReadAllText(owner)).RootElement.GetProperty("Id").GetString() : null;
        }
        catch { return null; /* отметка испорчена */ }
    }

    /// <summary>Незапечатанные рабочие папки профиля, целые (без отметок «запечатана» и «не до конца распакована»), от свежей к старой.</summary>
    internal static List<string> Leftovers(string id)
    {
        if (!Directory.Exists(ProfileStore.WebRoot)) return [];
        return Directory.GetDirectories(ProfileStore.WebRoot, ProfileStore.WorkPrefix + "*")
            .Where(IsWhole).Where(d => OwnerOf(d) == id)
            .OrderByDescending(Directory.GetCreationTimeUtc).ThenByDescending(LastWrite).ToList();
    }

    private static bool IsWhole(string dir) => Directory.Exists(dir)
        && !File.Exists(Path.Combine(dir, ProfileVault.SealedMarker)) && !File.Exists(Path.Combine(dir, ProfileVault.UnpackingMarker));

    /// <summary>В профиле есть данные сеанса, который так и не запечатался: открывать его нельзя, копия в архиве старее.</summary>
    public static bool HasLeftovers(string id)
    {
        try { return Leftovers(id).Count > 0; }
        catch (Exception ex) { PrivateJournal.LogGeneral("Рабочие папки профиля", ex); return false; }
    }

    /// <summary>
    /// Запечатывает в recovery.vault то, что осталось от прошлых сеансов профиля (он закрыт). Папок несколько — берётся самая свежая: папка создаётся
    /// при открытии профиля, поэтому позже созданная новее. Более старые после этого удаляются с записью в журнал; а если по времени не понять,
    /// какая свежее, — запечатываются рядом отдельными файлами (<see cref="ProfileStore.OldCopyPath"/>), чтобы ничего не пропало молча.
    /// </summary>
    /// <returns>false — движок так и держит самую свежую папку: ничего не тронуто, профиль открывать нельзя. Не прочиталась — исключение.</returns>
    public static bool SealLeftovers(string id, byte[] publicKey, DateTime stamp, TimeSpan engineWait)
    {
        while (Leftovers(id) is { Count: > 0 } left)
            if (SealThese(left, id, publicKey, stamp, engineWait) is { } done) return done;
        return true;
    }

    /// <summary>То же для уже известных папок, от свежей к старой: других не ищет и не трогает.</summary>
    /// <returns>null — пока ждали, самую свежую запечатал другой (сторож или запуск): ничего не сделано.</returns>
    internal static bool? SealThese(List<string> left, string id, byte[] publicKey, DateTime stamp, TimeSpan engineWait)
    {
        var newest = left[0];
        using var lk = Lock(newest);
        if (!IsWhole(newest)) return null;
        if (!Released(newest)) return false;
        // Самая свежая уходит последней: прервали на любом шаге — в следующий раз всё повторится с начала, и старая не ляжет поверх неё.
        foreach (var dir in left.Skip(1).Where(d => !IsClearlyOlder(d, newest)))
        {
            using var other = Lock(dir);
            if (!IsWhole(dir)) continue;
            if (!Released(dir)) return false;
            Journal.LogGeneral("Две рабочие папки профиля с паролем, по времени не ясно, какая свежее: вторая сохранена отдельным файлом *.old.vault");
            ProfileVault.SealFolder(dir, ProfileStore.OldCopyPath(id, Path.GetFileName(dir)), publicKey, stamp);
        }
        ProfileVault.SealFolder(newest, ProfileStore.RecoveryVaultPath(id), publicKey, stamp, deleteAfter: false);
        foreach (var dir in left.Skip(1))
        {
            using var other = Lock(dir);
            if (!IsWhole(dir)) continue;
            Journal.LogGeneral("Рабочая папка более старого сеанса профиля с паролем удалена: есть свежее");
            ProfileVault.DeleteSealed(dir);
            if (IsWhole(dir)) return false; // даже отметку не поставить — попробуем в другой раз
        }
        ProfileVault.DeleteSealed(newest);
        return true;

        bool Released(string dir)
        {
            if (EngineFolders.WaitReleased(dir, engineWait)) return true;
            Journal.LogGeneral("Рабочая папка профиля с паролем не запечатана: движок её не отпустил. Папка оставлена до следующего раза");
            return false;
        }
    }

    /// <summary>Создана раньше, и последняя запись в ней тоже раньше. Одно с другим не сходится (переводили часы) — порядок не ясен.</summary>
    private static bool IsClearlyOlder(string dir, string newest)
    {
        var margin = TimeSpan.FromSeconds(2);
        return Directory.GetCreationTimeUtc(newest) - Directory.GetCreationTimeUtc(dir) > margin && LastWrite(newest) - LastWrite(dir) > margin;
    }

    private static DateTime LastWrite(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Select(f => f.LastWriteTimeUtc).DefaultIfEmpty().Max();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; } // не узнали — порядок будет «не ясен»
    }
}

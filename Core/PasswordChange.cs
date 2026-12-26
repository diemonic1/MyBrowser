using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Установка и снятие пароля профиля на диске: выход, падение или выключенное питание на любом шаге не теряют данных.
///
/// Решает config.json: есть в нём ключи профиля — действуют зашифрованные копии, нет — открытые. Рядом лежит отметка
/// <c>Profiles\&lt;id&gt;.change.json</c>: она появляется до первого файла смены и уходит последней. По ней <see cref="Settle"/> (сразу после смены,
/// после ошибки и при запуске) убирает копии, которые больше не действуют. Открытые удаляются, только когда зашифрованные доказанно целы
/// (отпечаток тот же, что после проверки ключом) и не старее; любое сомнение — ничего не удалять, записать в журнал.
/// </summary>
public static class PasswordChange
{
    private const string Suffix = ".change.json";

    private sealed class Mark
    {
        /// <summary>true — пароль задают, false — снимают.</summary>
        public bool Sets { get; set; }
        /// <summary>Каким ключом закрыты зашифрованные копии.</summary>
        public string PublicKey { get; set; } = "";
        /// <summary>Отпечатки data.vault и архива движка: проверенного ключом и записанных после него (последние два).</summary>
        public List<string> Data { get; set; } = new();
        public List<string> Web { get; set; } = new();
        /// <summary>Когда зашифрованные копии проверены; null — ещё нет.</summary>
        public DateTime? VerifiedUtc { get; set; }
        /// <summary>Решение записано в config.json.</summary>
        public bool Committed { get; set; }
        /// <summary>Зашифрованные копии с тех пор переписаны — профилем пользовались с паролем.</summary>
        public bool Rewritten { get; set; }
        /// <summary>Что было в профиле: без этого действующая открытая копия — не целая.</summary>
        public bool HasData { get; set; }
        public bool HasWeb { get; set; }
        /// <summary>Отпечатки имён файлов, которые расшифровывает снятие пароля (сами имена открыто не лежат).</summary>
        public List<string> Written { get; set; } = new();
    }

    /// <summary>Только для тестов: зовётся между шагами, исключение изображает падение.</summary>
    internal static Action<string>? Checkpoint { get; set; }

    private static readonly object Gate = new();

    private static string PathOf(string id) => Path.Combine(ProfileStore.WebRoot, id + Suffix);

    /// <summary>Смена пароля не закончена или за ней не всё убрано.</summary>
    public static bool IsUnfinished(string id) => File.Exists(PathOf(id));

    // ───────────────────────────── шаги ─────────────────────────────

    /// <summary>
    /// Установка пароля, шаг 1: зашифровать данные закрытого профиля и проверить, что они читаются. Открытые не тронуты. Дальше вызвавший
    /// записывает ключи в config.json и зовёт <see cref="Finish"/>; не записал — <see cref="Settle"/>.
    /// </summary>
    public static void Seal(ProfileInfo p, ProfileCrypto crypto, byte[] privateKey, TimeSpan? engineWait = null)
    {
        SaveQueue.Flush();
        Settle(p);
        SetAside(p.Id);
        var dir = ProfileStore.ProfileDir(p.Id);
        var web = ProfileStore.PlainWebDir(p);
        if (!DataTransfer.WaitForBrowserExit(Path.Combine(web, "EBWebView", "lockfile"), engineWait ?? TimeSpan.FromSeconds(15)))
            throw new IOException("Браузерный движок профиля ещё не закрылся. Попробуйте через минуту.");
        var publicKey = Convert.FromBase64String(crypto.PublicKey);
        var mark = new Mark { Sets = true, PublicKey = crypto.PublicKey, HasData = HasData(dir), HasWeb = Directory.Exists(web) };
        Write(p, mark);
        Checkpoint?.Invoke("отметка");

        var plain = new FolderFiles(dir);
        var files = new Dictionary<string, byte[]>();
        foreach (var f in OpenFiles(dir))
            if (!f.EndsWith(".tmp") && !f.EndsWith(".bak")) files[f] = File.ReadAllBytes(plain.PathOf(f)); // не прочиталось — исключение, а не тихий пропуск
        var dataVault = ProfileStore.DataVaultPath(p.Id);
        ProfileVault.WriteFiles(dataVault, files, publicKey, p.CreatedUtc);
        Checkpoint?.Invoke("data.vault");
        if (!Same(files, ProfileVault.ReadFiles(dataVault, privateKey))) throw new InvalidDataException("Зашифрованная копия данных профиля не совпала с исходной.");
        mark.Data.Add(HashOf(dataVault));
        if (mark.HasWeb)
        {
            var webVault = ProfileStore.WebVaultPath(p.Id);
            ProfileVault.SealFolder(web, webVault, publicKey, p.CreatedUtc, deleteAfter: false);
            Checkpoint?.Invoke("архив движка");
            ProfileVault.Verify(webVault, privateKey);
            mark.Web.Add(HashOf(webVault));
        }
        mark.VerifiedUtc = DateTime.UtcNow;
        Write(p, mark);
        Checkpoint?.Invoke("проверено");
    }

    /// <summary>
    /// Снятие пароля, шаг 1: проверить зашифрованное, расшифровать в открытые папки и сверить. Зашифрованное не тронуто. Дальше — как у
    /// <see cref="Seal"/>. Прошлый сеанс уже запечатан (<see cref="ProfileRecovery.SealLeftovers"/>).
    /// </summary>
    public static void Unseal(ProfileInfo p, byte[] privateKey)
    {
        Settle(p); // открытое, не удалённое прошлой установкой, не должно смешаться с расшифрованным
        var dir = ProfileStore.ProfileDir(p.Id);
        var web = ProfileStore.PlainWebDir(p);
        var dataVault = ProfileStore.DataVaultPath(p.Id);
        var webVault = CurrentWebVault(p.Id);
        var vault = VaultFiles.Open(p, privateKey);
        try
        {
            vault.Flush();
            var files = vault.Snapshot();
            if (!Same(files, File.Exists(dataVault) ? ProfileVault.ReadFiles(dataVault, privateKey) : new()))
                throw new IOException("Данные последнего сеанса профиля не записались на диск — снять пароль сейчас нельзя. Проверьте, есть ли на диске место.");
            var mark = new Mark
            {
                PublicKey = p.Crypto!.PublicKey, HasData = files.ContainsKey(ProfileStore.DataFile), HasWeb = File.Exists(webVault),
                Written = files.Keys.Select(NameHash).ToList(),
            };
            if (File.Exists(dataVault)) mark.Data.Add(HashOf(dataVault));
            if (mark.HasWeb)
            {
                ProfileVault.Verify(webVault, privateKey);
                mark.Web.Add(HashOf(webVault));
            }
            mark.VerifiedUtc = DateTime.UtcNow;
            Write(p, mark);
            Checkpoint?.Invoke("отметка");

            var plain = new FolderFiles(dir);
            foreach (var (path, data) in files)
            {
                plain.WriteChecked(path, data, durable: true);
                if (!File.ReadAllBytes(plain.PathOf(path)).AsSpan().SequenceEqual(data)) throw new InvalidDataException("Расшифрованный файл профиля не совпал.");
                Checkpoint?.Invoke("файл");
            }
            // Остаток прошлой попытки не смешиваем с данными из архива.
            ProfileVault.DeleteFolder(web);
            if (Directory.Exists(web)) throw new IOException("Старая папка движка профиля занята. Перезапустите программу и попробуйте снова.");
            if (mark.HasWeb)
            {
                ProfileVault.UnsealFolder(webVault, web, privateKey);
                // Папка движка без пароля — обычная: снимаем скрытость, которую ставит распаковка.
                try { new DirectoryInfo(web).Attributes &= ~FileAttributes.Hidden; } catch { /* не важно */ }
            }
            Checkpoint?.Invoke("движок");
        }
        catch
        {
            vault.Close(); // незаписанное не теряется: VaultFiles повторит запись
            throw;
        }
        // Всё перенесено и проверено — сейф выбрасываем без записи (отложенная запись не воскресит data.vault).
        vault.Discard();
    }

    /// <summary>
    /// Решение записано в config.json: запомнить это и удалить копии, которые больше не действуют. false — удалено не всё, доделает запуск.
    /// </summary>
    public static bool Finish(ProfileInfo p)
    {
        if (p.HasPassword) IncognitoTemplate.Remove(p.Id); // по ней видно, какие у профиля расширения
        try
        {
            if (Read(p.Id) is not { } mark) return true;
            mark.Committed = true;
            Write(p, mark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrivateJournal.LogGeneral("Отметка о смене пароля профиля", ex);
            return false; // без отметки не удаляем: доделает следующий запуск
        }
        Checkpoint?.Invoke("решено");
        return Settle(p);
    }

    // ───────────────────────────── уборка ─────────────────────────────

    /// <summary>
    /// Доводит смену пароля до конца или откатывает её — смотря есть ли у профиля ключи (<paramref name="p"/> — как в config.json).
    /// Профиль закрыт. true — убирать больше нечего.
    /// </summary>
    public static bool Settle(ProfileInfo p)
    {
        try
        {
            if (Read(p.Id) is not { } mark) return !IsUnfinished(p.Id) || Doubt("отметка не читается");
            bool clean;
            if (p.Crypto is { } crypto)
            {
                if (crypto.PublicKey != mark.PublicKey) return Doubt("ключи профиля другие");
                if (!mark.Sets && mark.Committed) return Doubt("пароль был снят, а в настройках он есть");
                clean = DropOpen(p, mark);
            }
            else
            {
                if (mark.Rewritten || mark.Sets && mark.Committed) return Doubt("пароль был задан, а в настройках его нет");
                clean = DropSealed(p, mark);
            }
            if (!clean) return false;
            Checkpoint?.Invoke("убрано");
            File.Delete(PathOf(p.Id));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrivateJournal.LogGeneral("Уборка после смены пароля профиля", ex);
            return false;
        }
    }

    private static bool Doubt(string why)
    {
        Journal.LogGeneral("Смена пароля профиля не закончена, лишние копии оставлены: " + why);
        return false;
    }

    /// <summary>Действуют зашифрованные копии — удалить открытые.</summary>
    private static bool DropOpen(ProfileInfo p, Mark mark)
    {
        if (mark.VerifiedUtc is not { } verified) return Doubt("зашифрованные копии не проверены");
        var dir = ProfileStore.ProfileDir(p.Id);
        var clean = true;
        // Снятие пароля удаляет за собой только то, что само расшифровало.
        var files = OpenFiles(dir).Where(f => mark.Sets || mark.Written.Contains(NameHash(WithoutTail(f)))).Select(f => Path.Combine(dir, f)).ToList();
        if (files.Count > 0)
        {
            if (!IsProven(ProfileStore.DataVaultPath(p.Id), mark.Data)) clean = Doubt("data.vault не тот, что проверен");
            else if (mark.Sets && files.Any(f => File.GetLastWriteTimeUtc(f) > verified)) clean = Doubt("открытые файлы новее зашифрованных");
            else
            {
                foreach (var f in files)
                {
                    clean &= TryDelete(f);
                    Checkpoint?.Invoke("удаление");
                }
                foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                    try { Directory.Delete(d); } catch { /* в ней осталось что-то ещё */ }
            }
        }
        var root = Path.Combine(ProfileStore.WebRoot, p.Id);
        if (Directory.Exists(root))
        {
            var engine = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(f => !ProfileVault.IsMarker(Path.GetFileName(f))).ToList();
            if (engine.Count > 0 && !IsProven(CurrentWebVault(p.Id), mark.Web)) return Doubt("архив движка не тот, что проверен");
            if (mark.Sets && engine.Any(f => File.GetLastWriteTimeUtc(f) > verified)) return Doubt("открытая папка движка новее архива");
            ProfileVault.DeleteSealed(ProfileStore.PlainWebDir(p));
            Checkpoint?.Invoke("удаление");
            ProfileVault.DeleteFolder(root);
            clean &= !Directory.Exists(root);
        }
        return clean;
    }

    /// <summary>Действуют открытые копии — удалить зашифрованные.</summary>
    private static bool DropSealed(ProfileInfo p, Mark mark)
    {
        if (mark.HasData && !HasData(ProfileStore.ProfileDir(p.Id)) || mark.HasWeb && !Directory.Exists(ProfileStore.PlainWebDir(p)))
            return Doubt("открытые данные профиля не на месте");
        var clean = true;
        foreach (var vault in new[] { ProfileStore.RecoveryVaultPath(p.Id), ProfileStore.WebVaultPath(p.Id), ProfileStore.DataVaultPath(p.Id) })
        {
            clean &= TryDelete(vault) & TryDelete(vault + ".tmp");
            Checkpoint?.Invoke("удаление");
        }
        return clean;
    }

    /// <summary>
    /// Запуск программы, до открытия профилей: закончить прерванные смены пароля и удаления профилей. Настройки не прочитались или взяты из резервной копии —
    /// чему верить, неясно, ничего не трогаем.
    /// </summary>
    public static void SettleAll()
    {
        try
        {
            var root = ProfileStore.WebRoot;
            if (!Directory.Exists(root) || !Store.Exists) return;
            foreach (var f in Directory.GetFiles(root, "*" + Suffix + ".tmp")) TryDelete(f);
            var ids = Directory.GetFiles(root, "*" + Suffix).Select(f => Path.GetFileName(f)[..^Suffix.Length]).ToList();
            var config = Store.Load(out var state);
            if (state != StoreState.Ok || Store.LoadProblem != null || !File.Exists(Path.Combine(Store.Dir, "config.json")))
            {
                if (ids.Count > 0) Doubt("настройки взяты не из основного файла");
                return;
            }
            ProfileStore.FinishDeleted(config);
            foreach (var id in ids)
                if (config.Profiles.FirstOrDefault(p => p.Id == id) is { } p) Settle(p);
                else TryDelete(PathOf(id)); // профиля больше нет
            foreach (var p in config.Profiles.Where(p => p.HasPassword && !ids.Contains(p.Id)))
                if (OpenFiles(ProfileStore.ProfileDir(p.Id)).Count > 0 || Directory.Exists(Path.Combine(root, p.Id)))
                    Journal.LogGeneral("У профиля с паролем есть открытые файлы без отметки, старее ли они зашифрованных — неизвестно: оставлены");
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Уборка после смены пароля", ex); }
    }

    /// <summary>Профиль удаляют со всеми данными.</summary>
    internal static void Forget(string id) => TryDelete(PathOf(id));

    // ───────────────────────────── отметка ─────────────────────────────

    /// <summary>
    /// Архив профиля сейчас заменят новым (<paramref name="tmp"/>). За сменой пароля ещё не убрано — запомнить отпечаток нового, иначе уборка
    /// сочла бы его неизвестным. Зовётся до подмены: после обрыва годятся оба.
    /// </summary>
    internal static void Replacing(string vaultPath, string tmp)
    {
        try
        {
            if (Owner(vaultPath) is not { } vault || !File.Exists(PathOf(vault.Id))) return;
            lock (Gate)
            {
                if (Read(vault.Id) is not { VerifiedUtc: not null } mark) return; // это пишет сама установка пароля
                var list = vault.IsData ? mark.Data : mark.Web;
                list.Add(HashOf(tmp));
                if (list.Count > 2) list.RemoveRange(0, list.Count - 2);
                mark.Rewritten = true;
                WriteFile(PathOf(vault.Id), mark, File.GetLastWriteTimeUtc(PathOf(vault.Id)));
            }
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Отметка о смене пароля профиля", ex); } // отпечаток не сойдётся — уборка ничего не удалит
    }

    private static (string Id, bool IsData)? Owner(string vaultPath)
    {
        bool Is(string path) => string.Equals(path, vaultPath, StringComparison.OrdinalIgnoreCase);
        var id = Path.GetFileName(Path.GetDirectoryName(vaultPath)!);
        if (Is(ProfileStore.DataVaultPath(id))) return (id, true);
        id = Path.GetFileName(vaultPath).Split('.')[0];
        return Is(ProfileStore.WebVaultPath(id)) || Is(ProfileStore.RecoveryVaultPath(id)) ? (id, false) : null;
    }

    private static Mark? Read(string id)
    {
        if (JsonFiles.ReadWithRetry(PathOf(id)) is not { } bytes) return null;
        try { return JsonSerializer.Deserialize<Mark>(bytes); }
        catch (JsonException) { return null; }
    }

    private static void Write(ProfileInfo p, Mark mark)
    {
        lock (Gate) WriteFile(PathOf(p.Id), mark, p.CreatedUtc);
    }

    private static void WriteFile(string path, Mark mark, DateTime stamp)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var fs = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, mark);
            fs.Flush(flushToDisk: true);
        }
        File.Move(path + ".tmp", path, overwrite: true);
        ProfileVault.Restamp(path, stamp);
    }

    // ───────────────────────────── мелочи ─────────────────────────────

    /// <summary>Архив движка, который откроется: спасённый после падения новее основного.</summary>
    private static string CurrentWebVault(string id) =>
        File.Exists(ProfileStore.RecoveryVaultPath(id)) ? ProfileStore.RecoveryVaultPath(id) : ProfileStore.WebVaultPath(id);

    private static bool HasData(string dir) =>
        File.Exists(Path.Combine(dir, ProfileStore.DataFile)) || File.Exists(Path.Combine(dir, ProfileStore.DataFile + ".bak"));

    /// <summary>Открытые файлы профиля, кроме аватарки: она открыта всегда.</summary>
    private static List<string> OpenFiles(string dir) =>
        new FolderFiles(dir).List("").Where(f => f != "avatar.png" && !f.StartsWith("data.vault", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Рядом с файлом запись оставляет его прежнюю копию и временный файл.</summary>
    private static string WithoutTail(string file) => file.EndsWith(".bak") || file.EndsWith(".tmp") ? file[..^4] : file;

    private static bool IsProven(string vault, List<string> hashes) => File.Exists(vault) && hashes.Contains(HashOf(vault));

    private static string HashOf(string file)
    {
        using var fs = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static string NameHash(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant())));

    private static bool Same(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b) =>
        a.Count == b.Count && a.All(f => b.TryGetValue(f.Key, out var data) && data.AsSpan().SequenceEqual(f.Value));

    /// <summary>У профиля без пароля — зашифрованные копии неизвестно откуда: в сторону, иначе после установки пароля открылись бы они.</summary>
    private static void SetAside(string id)
    {
        foreach (var vault in new[] { ProfileStore.RecoveryVaultPath(id), ProfileStore.WebVaultPath(id), ProfileStore.DataVaultPath(id) })
        {
            if (!File.Exists(vault)) continue;
            Directory.CreateDirectory(ProfileStore.WebRoot);
            File.Move(vault, ProfileStore.OldCopyPath(id, Guid.NewGuid().ToString("N")[..8]));
        }
    }

    private static bool TryDelete(string file)
    {
        try
        {
            if (!File.Exists(file)) return true;
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrivateJournal.LogGeneral("Лишняя копия данных профиля не удалилась, повторю при следующем запуске", ex);
            return false;
        }
    }
}

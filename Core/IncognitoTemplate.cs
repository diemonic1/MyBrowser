using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Заготовка папки движка инкогнито: разрешённые расширения в ней уже установлены, а сайтов в ней не открывали никогда. Сессия берёт её
/// копию (<see cref="Take"/>) и потом удаляется целиком — обратно в заготовку не попадает ничего, поэтому и вычищать из неё нечего.
/// Без заготовки расширения ставились бы каждую сессию заново: с блокировщиком рекламы это 15 секунд и приветственные страницы.
/// <para>
/// Своя у каждого профиля без пароля; профиль с паролем её не имеет: по ней видно, какие у него расширения. Рядом лежит запасная копия — её
/// сессия забирает сразу, без копирования. Обе готовятся в обычной папке инкогнито (<c>i-…</c>) и встают на место целиком: недоделанных не
/// бывает. Методы — не из потока интерфейса.
/// </para>
/// </summary>
public static class IncognitoTemplate
{
    /// <summary>Что в заготовке: расширения (id → загруженная копия, <see cref="ExtensionProfileState.Folder"/>) и версия движка, который её сделал.</summary>
    public sealed record Contents(Dictionary<string, string> Extensions, string Engine)
    {
        /// <summary>Сделана этим движком и ровно с этими расширениями: обновлять нечего.</summary>
        public bool Matches(IReadOnlyDictionary<string, string> extensions, string engine) =>
            Engine == engine && Extensions.Count == extensions.Count && Extensions.All(x => extensions.TryGetValue(x.Key, out var folder) && folder == x.Value);
    }

    private const string Prefix = "t-", SparePrefix = "s-";
    private const string ContentsFile = "template.json", EngineDir = "EBWebView";

    /// <summary>Заготовку не заменяют и не удаляют, пока с неё снимают копию.</summary>
    private static readonly object Gate = new();

    /// <summary>Кэши движок заводит сам, а каждый лишний файл в папке EFS — это время открытия. В ScriptCache — сами сервис-воркеры расширений, он нужен.</summary>
    private static readonly HashSet<string> Caches = new(DataTransfer.SkipDirs.Where(d => d != "ScriptCache"), StringComparer.OrdinalIgnoreCase);

    internal static string PathOf(string profileId) => Path.Combine(IncognitoFolders.Root, Prefix + profileId);
    internal static string SparePathOf(string profileId) => Path.Combine(IncognitoFolders.Root, SparePrefix + profileId);

    /// <summary>Что в заготовке профиля; null — её нет.</summary>
    public static Contents? Read(string profileId) => ReadFrom(PathOf(profileId));

    private static Contents? ReadFrom(string folder)
    {
        try
        {
            var file = Path.Combine(folder, ContentsFile);
            return File.Exists(file) && Directory.Exists(Path.Combine(folder, EngineDir))
                && JsonSerializer.Deserialize<Contents>(File.ReadAllText(file)) is { Extensions: not null, Engine: not null } c ? c : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { Journal.Log(ex); return null; }
    }

    /// <summary>
    /// Кладёт копию заготовки в новую папку сессии (<see cref="IncognitoFolders.Create"/>, движок в ней ещё не запускали). Не вышло — папка
    /// остаётся как новая: сессия поставит расширения сама.
    /// </summary>
    /// <param name="allowed">Разрешённые расширения (id). Есть в заготовке другое — она не берётся: иначе оно успело бы поработать.</param>
    /// <param name="useSpare">Забрать запасную копию, если она есть; false — она останется.</param>
    /// <returns>Что в папке теперь есть; null — подходящей заготовки нет.</returns>
    public static Contents? Take(string profileId, string folder, IReadOnlyCollection<string>? allowed, bool useSpare = true)
    {
        if (!IncognitoFolders.IsOurs(folder)) return null;
        lock (Gate)
        {
            if (Read(profileId) is not { } contents || allowed != null && contents.Extensions.Keys.Except(allowed).Any()) return null;
            var target = Path.Combine(folder, EngineDir);
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, true);
                var spare = SparePathOf(profileId);
                if (useSpare && ReadFrom(spare) != null)
                {
                    Directory.Move(Path.Combine(spare, EngineDir), target); // с этого мига запасной нет: двум сессиям одна не достанется
                    ProfileVault.DeleteFolder(spare);
                }
                else Copy(Path.Combine(PathOf(profileId), EngineDir), target);
                return contents;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                Journal.Log(ex);
                ProfileVault.DeleteFolder(target);
                EngineSettings.StayOutOfBackground(folder);
                return null;
            }
        }
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        // В папке EFS дорого создание файла, а не запись, поэтому потоков много (docs/ARCHITECTURE.md, п. 60). File.Copy такие файлы копирует ещё вдвое дольше.
        Parallel.ForEach(Directory.GetFiles(from, "*", SearchOption.AllDirectories), new ParallelOptions { MaxDegreeOfParallelism = 16 }, file =>
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            using var output = new FileStream(Path.Combine(to, Path.GetRelativePath(from, file)), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
            input.CopyTo(output, 1 << 20);
        });
    }

    /// <summary>
    /// Папка <paramref name="folder"/>, где поставили расширения и не открывали ни одного сайта, становится заготовкой профиля; прежняя
    /// удаляется вместе с запасной копией. Движок папку уже отпустил.
    /// </summary>
    /// <param name="allowed">Профиль всё ещё есть и без пароля. Спрашивается под замком: удаление (<see cref="Remove"/>) мимо не проскочит.</param>
    /// <returns>Встала на место. Нет — папку надо удалить.</returns>
    public static bool Publish(string folder, string profileId, Contents contents, Func<bool> allowed)
    {
        if (!IncognitoFolders.IsOurs(folder)) return false;
        foreach (var dir in Directory.GetDirectories(folder, "*", SearchOption.AllDirectories))
            if (Caches.Contains(Path.GetFileName(dir)) && Directory.Exists(dir)) Directory.Delete(dir, true);
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            if (Path.GetFileName(file) is "LOG" or "LOG.old" || DataTransfer.SkipFiles.Contains(Path.GetFileName(file))) File.Delete(file);
        lock (Gate)
        {
            if (!allowed()) return false;
            Remove(profileId);
            return Place(folder, PathOf(profileId), contents);
        }
    }

    /// <summary>Готовит запасную копию через папку <paramref name="folder"/>. Уже есть или копировать не с чего — ничего не делает.</summary>
    /// <returns>Папка встала на место. Нет — её надо удалить.</returns>
    public static bool Refill(string profileId, string folder, Func<bool> allowed)
    {
        lock (Gate)
        {
            if (!allowed() || Read(profileId) == null || ReadFrom(SparePathOf(profileId)) != null) return false;
            ProfileVault.DeleteFolder(SparePathOf(profileId)); // остаток, если был
            IncognitoFolders.Create(folder, IncognitoStorage.TempFolder);
            return Take(profileId, folder, allowed: null, useSpare: false) is { } contents && Place(folder, SparePathOf(profileId), contents);
        }
    }

    private static bool Place(string folder, string target, Contents contents)
    {
        if (Directory.Exists(target)) return false; // прежняя не удалилась
        using (var stream = File.Create(Path.Combine(folder, ContentsFile)))
        {
            JsonSerializer.Serialize(stream, contents);
            stream.Flush(flushToDisk: true);
        }
        Directory.Move(folder, target);
        return true;
    }

    /// <summary>Профиль удаляют, задают ему пароль, или в инкогнито больше не разрешено ни одно расширение.</summary>
    public static void Remove(string profileId)
    {
        lock (Gate)
            foreach (var folder in new[] { PathOf(profileId), SparePathOf(profileId) })
            {
                if (!Directory.Exists(folder)) continue;
                // Удалится не всё — остаток заготовкой уже не сочтут.
                try { File.Delete(Path.Combine(folder, ContentsFile)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); }
                ProfileVault.DeleteFolder(folder);
            }
    }

    /// <summary>При запуске: убрать заготовки профилей, которых больше нет или у которых теперь пароль.</summary>
    /// <param name="keep">Id профилей без пароля.</param>
    public static void CleanUp(IReadOnlyCollection<string> keep)
    {
        try
        {
            if (!Directory.Exists(IncognitoFolders.Root)) return;
            foreach (var folder in Directory.GetDirectories(IncognitoFolders.Root))
            {
                var name = Path.GetFileName(folder);
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) && !name.StartsWith(SparePrefix, StringComparison.Ordinal)) continue;
                if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // ссылка на чужое место
                if (!keep.Contains(name[Prefix.Length..])) Remove(name[Prefix.Length..]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); }
    }
}

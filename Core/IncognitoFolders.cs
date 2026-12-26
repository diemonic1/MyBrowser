using System.Security.Cryptography;

namespace MyBrowser;

/// <summary>Как движок хранит страницы инкогнито. Выбирается при начале сессии и до её конца не меняется.</summary>
public enum IncognitoStorage
{
    /// <summary>Приватный режим WebView2: страницы — только в памяти движка. Расширения в нём не работают.</summary>
    Private,
    /// <summary>Обычный профиль движка во временной папке под EFS: нужен, когда расширению разрешили инкогнито. Папка удаляется после сессии.</summary>
    TempFolder,
}

/// <summary>
/// Папки движка инкогнито: у каждой сессии своя, <c>Store.WebDataDir\Incognito\i-…</c>, рядом — заготовки (<see cref="IncognitoTemplate"/>). Удаляются после закрытия движка, оставшиеся
/// (программу закрыли раньше, чем он завершился) — при следующем запуске. В экспорт не входят (<see cref="DataTransfer"/>).
/// </summary>
public static class IncognitoFolders
{
    public const string RootName = "Incognito";
    private const string Prefix = "i-";

    public static string Root => Path.Combine(Store.WebDataDir, RootName);

    /// <summary>Приватный режим надёжнее (на диск страницы не попадают), но расширения в нём не запускаются.</summary>
    public static IncognitoStorage Choose(bool anyExtensionAllowed) => anyExtensionAllowed ? IncognitoStorage.TempFolder : IncognitoStorage.Private;

    /// <summary>Место для папки новой сессии; на диске её ещё нет.</summary>
    public static string NewPath() => Path.Combine(Root, Prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());

    /// <summary>Создаёт папку сессии. Временная закрывается EFS до первого файла движка, как рабочие папки профилей.</summary>
    public static void Create(string folder, IncognitoStorage storage, Action<string>? protect = null)
    {
        if (storage == IncognitoStorage.TempFolder)
        {
            (protect ?? ProfileVault.PrepareWorkFolder)(folder);
            PrepareEngine(folder);
        }
        else Directory.CreateDirectory(folder);
    }

    /// <summary>
    /// Расширение с разрешением «background» не даёт движку завершиться и после закрытия всех страниц — папка сессии осталась бы на диске.
    /// Аргументом движка это не отключается, только его настройкой.
    /// </summary>
    internal static void PrepareEngine(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "EBWebView"));
        File.WriteAllText(Path.Combine(folder, "EBWebView", "Local State"), """{"background_mode":{"enabled":false}}""");
    }

    /// <summary>Папка сессии инкогнито — и имя, и место наши: другое уборка не трогает.</summary>
    public static bool IsOurs(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var name = Path.GetFileName(full);
        return name.Length == Prefix.Length + 16 && name.StartsWith(Prefix, StringComparison.Ordinal)
            && name.AsSpan(Prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0
            && string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Удаляет папку сессии, если движок её отпустил (ждёт до <paramref name="wait"/>). Не из потока интерфейса.</summary>
    /// <returns>Папки больше нет.</returns>
    public static bool Remove(string folder, TimeSpan wait)
    {
        if (!IsOurs(folder)) return false;
        if (!Directory.Exists(folder)) return true;
        // Ссылка на другое место вместо папки: удалили бы чужое.
        if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        if (!DataTransfer.WaitForBrowserExit(Path.Combine(folder, "EBWebView", "lockfile"), wait)) return false;
        ProfileVault.DeleteFolder(folder);
        return !Directory.Exists(folder);
    }

    /// <summary>Папки, оставшиеся от прошлых запусков: движок мог ещё завершаться, когда программа вышла.</summary>
    /// <param name="keep">Папки этого запуска: инкогнито могли открыть раньше, чем дошла уборка.</param>
    public static void CleanUp(Func<string, bool>? keep = null, TimeSpan? wait = null)
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var folder in Directory.GetDirectories(Root))
                if (keep?.Invoke(folder) != true) Remove(folder, wait ?? TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); }
    }
}

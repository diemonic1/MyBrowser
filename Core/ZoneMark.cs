namespace MyBrowser;

/// <summary>
/// Метка Windows «файл из интернета» (поток Zone.Identifier): по ней Windows предупреждает перед запуском. Движок в обычном профиле пишет в неё
/// и полные адреса файла и страницы.
/// </summary>
public static class ZoneMark
{
    private const string Internet = "3";

    /// <summary>
    /// Убирает из метки адреса, само предупреждение остаётся. Начало метки переписывается теми же словами и только
    /// потом обрезается хвост: на полпути файл без предупреждения не остаётся. Не вышло — метка прежняя; метки нет — новой не появляется. Не из потока интерфейса.
    /// </summary>
    /// <returns>В метке нет адресов.</returns>
    public static bool RemoveAddresses(string path, int attempts = 5)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (i > 0) Thread.Sleep(200); // файл ещё держат движок или антивирус
            try
            {
                if (!File.Exists(path)) return true;
                using var mark = new FileStream(path + ":Zone.Identifier", FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                using var reader = new StreamReader(mark, leaveOpen: true);
                var clean = System.Text.Encoding.ASCII.GetBytes(Clean(reader.ReadToEnd()));
                mark.Position = 0;
                mark.Write(clean);
                mark.Flush();
                mark.SetLength(clean.Length);
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { /* занято или диск без меток (FAT) */ }
        }
        return false;
    }

    /// <summary>Метка без адресов. Зону строже «интернета» не ослабляет, мягче или без зоны — «интернет».</summary>
    internal static string Clean(string mark)
    {
        var zone = mark.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase))?["ZoneId=".Length..].Trim();
        return "[ZoneTransfer]\r\nZoneId=" + (zone == "4" ? zone : Internet) + "\r\n";
    }
}

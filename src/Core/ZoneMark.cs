namespace MyBrowser;

/// <summary>
/// The Windows "file from the internet" mark (the Zone.Identifier stream): by it Windows warns before running. In an ordinary profile the engine also writes
/// the full addresses of the file and page into it.
/// </summary>
public static class ZoneMark
{
    private const string Internet = "3";

    /// <summary>Puts the mark on a file the engine left without it; an existing one stays. A disk without marks (FAT) is not an error.</summary>
    public static void Put(string path)
    {
        try
        {
            if (File.Exists(path) && !File.Exists(path + ":Zone.Identifier")) File.WriteAllText(path + ":Zone.Identifier", Clean(""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { /* no marks here */ }
    }

    /// <summary>
    /// Removes the addresses from the mark, the warning itself remains. The start of the mark is overwritten with the same words and only
    /// then the tail is cut: halfway through, the file is never left without the warning. On failure the mark stays; if there is no mark, none appears. Not from the UI thread.
    /// </summary>
    /// <returns>The mark has no addresses.</returns>
    public static bool RemoveAddresses(string path, int attempts = 5)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (i > 0) Thread.Sleep(200); // the engine or an antivirus still holds the file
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { /* busy or a disk without marks (FAT) */ }
        }
        return false;
    }

    /// <summary>The mark without addresses. A zone stricter than "internet" is not weakened, softer or without a zone becomes "internet".</summary>
    internal static string Clean(string mark)
    {
        var zone = mark.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase))?["ZoneId=".Length..].Trim();
        return "[ZoneTransfer]\r\nZoneId=" + (zone == "4" ? zone : Internet) + "\r\n";
    }
}

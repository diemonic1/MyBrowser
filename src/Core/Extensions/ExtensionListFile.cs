using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>
/// A list of extensions in a text file: a line per extension, "name | version | enabled | Web Store address or folder".
/// Only the address (or id) is required when reading: a hand-typed list works too.
/// </summary>
public static class ExtensionListFile
{
    /// <summary>The words for "enabled" and "disabled" in the file: both Russian and English are read, since lists are moved between computers with different languages.</summary>
    private static readonly string[] OnTexts = ["включено", "on"], OffTexts = ["выключено", "off"];
    private static string StateText(bool on) => (on ? OnTexts : OffTexts)[Languages.Base(L.Code) == "ru" ? 0 : 1];
    private const long MaxBytes = 4 * 1024 * 1024;

    /// <summary>A list line: a Web Store extension has <see cref="Id"/>, an unpacked one has <see cref="Folder"/>.</summary>
    public sealed record Item(string Name, string Version, bool Enabled, string? Id, string? Folder);

    /// <summary>Extensions from the file and the number of lines in which no extension was found.</summary>
    public sealed record Content(List<Item> Items, int Unread);

    // The id is exactly 32 letters a–p, not part of a longer word; the store address may surround it.
    private static readonly Regex StoreId = new(@"(?:https?://[^\s|]*)?(?<![A-Za-z0-9])([a-p]{32})(?![A-Za-z0-9])[^\s|]*", RegexOptions.CultureInvariant);
    // Only a folder on this computer's disk: a network path from someone else's file must not be opened (Windows would send the user's logon there).
    private static readonly Regex LocalFolder = new(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);
    private static readonly Regex VersionText = new(@"^\d+(\.\d+)*$", RegexOptions.CultureInvariant);

    public static string Write(IEnumerable<Item> items, DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + L.T("extensions.list_file.header", ("date", L.Date(now, "dd.MM.yyyy"))));
        sb.AppendLine("# " + L.T("extensions.list_file.how_to"));
        sb.AppendLine("# " + L.T("extensions.list_file.format", ("on", StateText(true)), ("off", StateText(false))));
        sb.AppendLine();
        foreach (var i in items)
        {
            var name = Regex.Replace(i.Name, @"\s+", " ").Trim().TrimStart('#');
            sb.AppendLine($"{name} | {i.Version} | {StateText(i.Enabled)} | {(i.Folder ?? ExtensionLibrary.StoreUrl(i.Id!))}");
        }
        return sb.ToString();
    }

    public static Content ReadFile(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException(L.T("extensions.list_file.too_big"));
        return Read(File.ReadAllText(path));
    }

    public static Content Read(string text)
    {
        var items = new List<Item>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unread = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split('|', StringSplitOptions.TrimEntries).ToList();
            string? id = null, folder = null;
            if (LocalFolder.IsMatch(parts[^1]))
            {
                folder = parts[^1];
                parts.RemoveAt(parts.Count - 1);
            }
            else if (StoreId.Matches(line).LastOrDefault() is { } m)
            {
                id = m.Groups[1].Value;
                parts = line.Remove(m.Index, m.Length).Split('|', StringSplitOptions.TrimEntries).ToList();
            }
            else
            {
                unread++;
                continue;
            }
            if (!seen.Add(id ?? folder!)) continue;

            parts.RemoveAll(p => p.Length == 0);
            var enabled = true;
            if (parts.Count > 0 && (IsAny(parts[^1], OnTexts) || IsAny(parts[^1], OffTexts)))
            {
                enabled = IsAny(parts[^1], OnTexts);
                parts.RemoveAt(parts.Count - 1);
            }
            var version = "";
            if (parts.Count > 1 && VersionText.IsMatch(parts[^1]))
            {
                version = parts[^1];
                parts.RemoveAt(parts.Count - 1);
            }
            // The name itself may contain "|" too.
            var name = string.Join(" | ", parts);
            items.Add(new Item(name.Length > 0 ? name : id ?? Path.GetFileName(folder!.TrimEnd('\\', '/')), version, enabled, id, folder));
        }
        return new Content(items, unread);
    }

    private static bool IsAny(string text, string[] words) => words.Contains(text, StringComparer.OrdinalIgnoreCase);

    /// <summary>The list line for an extension from the library.</summary>
    public static Item From(ExtensionEntry e, string name, bool enabled) =>
        e.IsDev && e.SourcePath != null ? new Item(name, e.Version, enabled, null, e.SourcePath) : new Item(name, e.Version, enabled, e.Id, null);

    /// <summary>This extension in the library; null: not installed yet.</summary>
    public static ExtensionEntry? Installed(Item item) => item.Id != null
        ? ExtensionLibrary.Find(item.Id)
        : ExtensionLibrary.Entries.FirstOrDefault(e => e.IsDev && e.SourcePath != null && SamePath(e.SourcePath, item.Folder!));

    private static bool SamePath(string a, string b)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>Installs the extension: from the Web Store as a fresh version, an unpacked one from its folder.</summary>
    public static Task<ExtensionEntry> InstallAsync(Item item) => item.Id != null
        ? ExtensionLibrary.InstallFromStoreAsync(item.Id)
        : Task.Run(() => ExtensionLibrary.InstallFolder(item.Folder!, ExtensionSource.Unpacked, item.Folder));
}

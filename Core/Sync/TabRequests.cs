using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>A request to close a tab on another device (docs/SYNC.md, 5.4): that device closes it if its address is still the same.</summary>
public sealed class TabRequest
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>When asked, ms UTC.</summary>
    public long At { get; set; }
}

/// <summary>Own requests of a profile (device → requests). They lie in the profile files: for a password-protected profile encrypted like everything else.</summary>
public static class TabRequests
{
    private const string FileName = "sync-q.json";
    private static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    private static readonly object Gate = new();

    public static bool IsId(string? id) => id != null && Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,64}$");

    public static Dictionary<string, List<TabRequest>> Read(ProfileFiles files)
    {
        lock (Gate) return files.ReadJson<Dictionary<string, List<TabRequest>>>(FileName, SyncProfile.Json) ?? new();
    }

    public static void Add(ProfileFiles files, string device, TabState tab)
    {
        if (!IsId(tab.Id)) return;
        lock (Gate)
        {
            var all = Read(files);
            if (!all.TryGetValue(device, out var list)) all[device] = list = new();
            if (list.Any(r => r.Id == tab.Id && r.Url == tab.Url)) return;
            list.Add(new TabRequest { Id = tab.Id!, Url = tab.Url, At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            Write(files, all);
        }
    }

    /// <summary>
    /// Removes carried-out ones: that device has no such tab any more. <paramref name="tabsOf"/>: its tabs, null: not known yet;
    /// <paramref name="exists"/>: whether such a device exists in the cloud. Returns the remaining ones.
    /// </summary>
    public static Dictionary<string, List<TabRequest>> Prune(ProfileFiles files, Func<string, bool> exists, Func<string, List<TabState>?> tabsOf)
    {
        lock (Gate)
        {
            var all = Read(files);
            if (all.Count == 0) return all;
            var old = DateTimeOffset.UtcNow.Subtract(Keep).ToUnixTimeMilliseconds();
            var removed = 0;
            foreach (var (device, list) in all.ToList())
            {
                var tabs = tabsOf(device);
                removed += list.RemoveAll(r => r.At < old || !exists(device) || tabs != null && !tabs.Any(t => t.Id == r.Id && t.Url == r.Url));
                if (list.Count == 0) all.Remove(device);
            }
            if (removed > 0) Write(files, all);
            return all;
        }
    }

    private static void Write(ProfileFiles files, Dictionary<string, List<TabRequest>> all) =>
        files.Write(FileName, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(all, SyncProfile.Json));
}

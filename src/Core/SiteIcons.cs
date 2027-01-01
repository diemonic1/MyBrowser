namespace MyBrowser;

/// <summary>Icons are saved by page address ("web.telegram.org"), while site data is grouped by domain ("telegram.org").</summary>
public static class SiteIcons
{
    /// <summary>
    /// Whose icon to show for a domain: its own, otherwise of a subdomain, the nearest and then the shortest one. null: none is saved.
    /// </summary>
    /// <param name="hosts">Hosts with a saved icon.</param>
    public static string? HostFor(string domain, IEnumerable<string> hosts) => domain.Length == 0 ? null : hosts
        .Where(h => h.Equals(domain, StringComparison.OrdinalIgnoreCase) || h.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
        .OrderBy(h => h.Count(c => c == '.')).ThenBy(h => h.Length).ThenBy(h => h, StringComparer.Ordinal).FirstOrDefault();
}

namespace MyBrowser;

/// <summary>
/// Уведомление по счётчику непрочитанных — для сайтов, которые сами уведомлений не присылают (например, мобильная
/// версия ВКонтакте): счётчик вырос, а за несколько секунд уведомления от приложения не пришло — показываем своё.
/// </summary>
public partial class MainWindow
{
    private static readonly Dictionary<string, (int Badge, DateTime FirstSeenUtc)> _badgeSeen = new();
    private static readonly Dictionary<string, DateTime> _lastSiteNotice = new();

    private void WatchBadge(PinnedSite site)
    {
        var now = DateTime.UtcNow;
        if (!_badgeSeen.TryGetValue(site.Id, out var seen))
        {
            // Первое значение — то, что накопилось до загрузки страницы: о нём не уведомляем.
            _badgeSeen[site.Id] = (site.Badge, now);
            return;
        }
        var previous = seen.Badge;
        _badgeSeen[site.Id] = (site.Badge, seen.FirstSeenUtc);
        if (site.Badge <= previous) return;
        // Пока страница только загружается, счётчик скачет — первые 20 секунд молчим.
        if (now - seen.FirstSeenUtc < TimeSpan.FromSeconds(20)) return;
        _ = NotifyBadgeRiseAsync(site, previous, now);
    }

    private async Task NotifyBadgeRiseAsync(PinnedSite site, int previous, DateTime roseAt)
    {
        // Даём приложению время прислать своё уведомление (Telegram, Discord…) — тогда своё не нужно.
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (_notifier == null || site.Badge <= previous) return;
        if (_lastSiteNotice.TryGetValue(site.Id, out var noticed) && noticed > roseAt - TimeSpan.FromSeconds(10)) return;
        // Приложение сейчас перед глазами — уведомлять незачем.
        if (site.IsInPopup || (_active == site && IsActive && WindowState != System.Windows.WindowState.Minimized)) return;
        // Пока не прочитаны, новые уведомления по тому же приложению не чаще раза в 30 секунд.
        if (_lastSiteNotice.TryGetValue(site.Id, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(30)) return;
        _lastSiteNotice[site.Id] = DateTime.UtcNow;

        var added = site.Badge - previous;
        var record = new NotificationRecord
        {
            SiteId = site.Id,
            App = site.Name,
            Title = added == 1 ? "Новое сообщение" : $"Новых сообщений: {added}",
            Body = $"Непрочитанных: {site.BadgeText}",
            TimeUtc = DateTime.UtcNow,
        };
        _notifier.Show(record, site.Icon, () => OpenFromNotification(site, null));
    }
}

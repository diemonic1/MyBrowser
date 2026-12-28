namespace MyBrowser;

/// <summary>Популярный сервис для быстрого добавления на боковую панель.</summary>
public sealed record CatalogEntry(string Name, string Url, string Color, string Initials, string? IconUrl = null);

public static class Catalog
{
    // Адреса и «ручные» источники иконок взяты из каталога Nexus (MIT): для продуктов Google
    // автоматический поиск находит одну и ту же общую иконку «G», настоящие лежат на gstatic.
    public static readonly CatalogEntry[] All =
    {
        new("Telegram", "https://web.telegram.org/a/", "#2AABEE", "TG"),
        new("WhatsApp", "https://web.whatsapp.com", "#25D366", "WA"),
        new("Discord", "https://discord.com/app", "#5865F2", "DC"),
        new("VK", "https://vk.com", "#0077FF", "VK"),
        new("Slack", "https://app.slack.com/client", "#4A154B", "SL"),
        new("Messenger", "https://www.messenger.com", "#0084FF", "MS"),
        new("Microsoft Teams", "https://teams.microsoft.com", "#6264A7", "MT"),
        new("ChatGPT", "https://chatgpt.com/", "#10A37F", "GP"),
        new("Claude", "https://claude.ai", "#D97757", "CL"),
        new("Gmail", "https://mail.google.com", "#EA4335", "GM", "https://www.gstatic.com/images/branding/product/2x/gmail_2020q4_48dp.png"),
        new(L.T("services.yandex_mail"), "https://mail.yandex.ru", "#FC3F1D", L.T("services.yandex_mail_abbr")),
        new("Outlook", "https://outlook.live.com/mail/", "#0078D4", "OL"),
        new("Proton Mail", "https://mail.proton.me", "#6D4AFF", "PM"),
        new(L.T("services.google_calendar"), "https://calendar.google.com", "#4285F4", "GA", "https://ssl.gstatic.com/calendar/images/dynamiclogo_2020q4/calendar_31_2x.png"),
        new(L.T("services.google_drive"), "https://drive.google.com", "#1FA463", "GD", "https://ssl.gstatic.com/images/branding/product/2x/drive_2020q4_48dp.png"),
        new("Google Keep", "https://keep.google.com", "#FBBC04", "GK", "https://ssl.gstatic.com/keep/icon_2020q4v2_128.png"),
        new("Notion", "https://www.notion.so", "#111111", "NO"),
        new("Trello", "https://trello.com", "#0079BF", "TR"),
        new("Asana", "https://app.asana.com", "#F06A6A", "AS"),
        new("Todoist", "https://app.todoist.com", "#E44332", "TD"),
        new("Feedly", "https://feedly.com/", "#2BB24C", "FE"),
        new("Linear", "https://linear.app", "#5E6AD2", "LI"),
        new("GitHub", "https://github.com", "#24292F", "GH"),
        new("YouTube", "https://www.youtube.com", "#FF0000", "YT"),
        new("Twitch", "https://www.twitch.tv", "#9146FF", "TW"),
    };

    public static CatalogEntry? FindByUrl(string url)
    {
        var host = UrlUtil.HostOf(url);
        return All.FirstOrDefault(e => UrlUtil.HostOf(e.Url) == host);
    }
}

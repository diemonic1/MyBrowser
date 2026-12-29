namespace MyBrowser.Next;

/// <summary>
/// A small own list of popular services: only those for which search engines give no link in suggestions (Google Drive, Yandex Mail)
/// or give the wrong one (steam → steambuy.com, miro → mirsud.spb.ru). The rest <see cref="SiteSuggest"/> finds, no need to duplicate it.
/// </summary>
public static class ServiceList
{
    /// <summary>Names: how people type it, comma separated, lowercase. Order is importance: for "google" (in Russian) Google itself comes first.</summary>
    private sealed record Entry(string Title, string Url, string Names, string? Icon = null);

    private const string G = "https://ssl.gstatic.com/";

    private static readonly Entry[] All =
    [
        new("Google", "https://www.google.com/", "гугл,google"),
        new(L.T("services.yandex"), "https://ya.ru/", "яндекс,yandex"),

        new(L.T("services.gmail"), "https://mail.google.com/", "гугл почта,google почта,google mail,gmail,гмайл,гмейл,джимейл,почта гугл", "https://www.gstatic.com/images/branding/product/2x/gmail_2020q4_48dp.png"),
        new(L.T("services.google_drive"), "https://drive.google.com/", "гугл диск,google диск,google drive,гугл драйв,диск гугл", G + "images/branding/product/2x/drive_2020q4_48dp.png"),
        new(L.T("services.google_docs"), "https://docs.google.com/document/", "гугл документы,гугл докс,google документы,google docs", G + "docs/documents/images/kix-favicon-2023q4.ico"),
        new(L.T("services.google_sheets"), "https://docs.google.com/spreadsheets/", "гугл таблицы,гугл шитс,google таблицы,google sheets", G + "docs/spreadsheets/favicon3.ico"),
        new(L.T("services.google_slides"), "https://docs.google.com/presentation/", "гугл презентации,гугл слайды,google презентации,google slides", G + "docs/presentations/images/favicon-2023q4.ico"),
        new(L.T("services.google_forms"), "https://docs.google.com/forms/", "гугл формы,google формы,google forms", G + "docs/spreadsheets/forms/favicon_qp2.png"),
        new("Google Meet", "https://meet.google.com/", "гугл мит,гугл митс,google meet"),
        new(L.T("services.google_calendar"), "https://calendar.google.com/", "гугл календарь,google календарь,google calendar", G + "calendar/images/dynamiclogo_2020q4/calendar_31_2x.png"),
        new(L.T("services.google_maps"), "https://www.google.com/maps/", "гугл карты,гугл мапс,google карты,google maps", G + "images/branding/product/2x/maps_48dp.png"),
        new(L.T("services.google_translate"), "https://translate.google.com/", "гугл переводчик,гугл транслейт,google переводчик,google translate", G + "images/branding/product/2x/translate_48dp.png"),
        new(L.T("services.google_images"), "https://images.google.com/", "гугл картинки,гугл имейджес,google картинки,google images,картинки гугл"),
        new(L.T("services.google_photos"), "https://photos.google.com/", "гугл фото,google фото,google photos", G + "images/branding/product/2x/photos_48dp.png"),
        new("Google Keep", "https://keep.google.com/", "гугл кип,гугл заметки,google keep", G + "keep/icon_2020q4v2_128.png"),
        new("Google Play", "https://play.google.com/store", "гугл плей,google play,плей маркет,play market"),
        new(L.T("services.google_account"), "https://myaccount.google.com/", "гугл аккаунт,google аккаунт,google account,аккаунт гугл"),
        new("Gemini", "https://gemini.google.com/", "gemini,гемини,джемини"),
        new("NotebookLM", "https://notebooklm.google.com/", "notebooklm,ноутбук лм"),
        new(L.T("services.chrome_web_store"), "https://chromewebstore.google.com/", "chrome web store,магазин chrome,магазин хром,расширения chrome"),

        new(L.T("services.yandex_mail"), "https://mail.yandex.ru/", "яндекс почта,yandex почта,yandex mail,почта яндекс"),
        new(L.T("services.yandex_disk"), "https://disk.yandex.ru/", "яндекс диск,yandex диск,yandex disk,диск яндекс"),
        new(L.T("services.yandex_maps"), "https://yandex.ru/maps/", "яндекс карты,yandex карты,yandex maps"),
        new(L.T("services.yandex_market"), "https://market.yandex.ru/", "яндекс маркет,yandex market"),
        new(L.T("services.yandex_weather"), "https://yandex.ru/pogoda/", "яндекс погода,yandex погода"),
        new(L.T("services.yandex_telemost"), "https://telemost.yandex.ru/", "телемост,яндекс телемост"),
        new(L.T("services.yandex_calendar"), "https://calendar.yandex.ru/", "яндекс календарь"),
        new(L.T("services.yandex_docs"), "https://docs.yandex.ru/", "яндекс документы"),
        new(L.T("services.yandex_images"), "https://yandex.ru/images/", "яндекс картинки"),
        new(L.T("services.yandex_taxi"), "https://taxi.yandex.ru/", "яндекс такси,яндекс go,яндекс го"),
        new(L.T("services.yandex_travel"), "https://travel.yandex.ru/", "яндекс путешествия"),

        new("ChatGPT", "https://chatgpt.com/", "chatgpt,chat gpt,чат гпт,чатгпт,чат жпт,гпт"),
        new("Notion", "https://www.notion.com/", "notion,нотион,ноушен,ноушн"),
        new("Slack", "https://app.slack.com/", "slack,слак,слэк"),
        new("Asana", "https://app.asana.com/", "asana,асана"),
        new("Miro", "https://miro.com/", "miro,миро"),
        new("Trello", "https://trello.com/", "trello,трелло"),
        new("Jira", "https://www.atlassian.com/software/jira", "jira,джира,жира"),
        new("Zoom", "https://zoom.us/", "zoom,зум"),
        new("Microsoft Teams", "https://teams.microsoft.com/", "teams,microsoft teams,тимс"),
        new("GitLab", "https://gitlab.com/", "gitlab,гитлаб"),
        new("Stack Overflow", "https://stackoverflow.com/", "stackoverflow,stack overflow,стак оверфлоу,стековерфлоу"),
        new("Canva", "https://www.canva.com/", "canva,канва"),
        new(L.T("services.photoshop_web"), "https://photoshop.adobe.com/", "photoshop,фотошоп онлайн"),
        new("DeepL", "https://www.deepl.com/translator", "deepl,дипл"),
        new("Unity Asset Store", "https://assetstore.unity.com/", "unity asset store,asset store,юнити ассет стор,ассет стор"),

        new("Facebook", "https://www.facebook.com/", "facebook,фейсбук,фб"),
        new("X (Twitter)", "https://x.com/", "twitter,твиттер"),
        new("TikTok", "https://www.tiktok.com/", "tiktok,тикток,тик ток"),
        new("Twitch", "https://www.twitch.tv/", "twitch,твич"),
        new("Steam", "https://store.steampowered.com/", "steam,стим"),
        new(L.T("services.wikipedia"), "https://ru.wikipedia.org/", "википедия,wikipedia,вики"),
        new(L.T("services.mail_ru"), "https://e.mail.ru/", "майл ру,майл почта,почта майл,mail ru"),
        new(L.T("services.hh_ru"), "https://hh.ru/", "хедхантер,headhunter,хх ру"),
        new(L.T("services.2gis"), "https://2gis.ru/", "2гис,2gis,дубльгис"),
    ];

    /// <summary>
    /// Matching services: first those whose name starts with what was typed, then those where another word starts with it
    /// ("disk", in Russian → Google Drive, Yandex Disk). Keyboard layout does not matter, as with bookmarks.
    /// </summary>
    public static IEnumerable<SiteSuggest.Service> Find(string q)
    {
        var typed = new[] { q.ToLowerInvariant(), KeyboardLayout.ToRussian(q), KeyboardLayout.ToEnglish(q) }.Distinct().ToList();
        return All.Select(e => (Entry: e, Rank: Rank(e.Names.Split(','), typed))).Where(x => x.Rank > 0)
            .OrderByDescending(x => x.Rank).Select(x => new SiteSuggest.Service(x.Entry.Title, x.Entry.Url, Address(x.Entry.Url), x.Entry.Icon));
    }

    private static int Rank(string[] names, List<string> typed)
    {
        var best = 0;
        foreach (var name in names)
            foreach (var t in typed)
            {
                if (name == t) return 3;
                if (t.Length < 3) continue; // two letters would match far too much
                if (name.StartsWith(t, StringComparison.Ordinal)) best = Math.Max(best, 2);
                else if (name.Contains(" " + t, StringComparison.Ordinal)) best = Math.Max(best, 1);
            }
        return best;
    }

    /// <summary>The search engine sent the same service under another address: Gmail → gmail.com while the list has mail.google.com.</summary>
    public static bool Same(SiteSuggest.Service own, SiteSuggest.Service other) =>
        All.Any(e => e.Url == own.Url && e.Names.Split(',').Contains(other.Title.ToLowerInvariant()));

    /// <summary>Address to show: for pages of one site (yandex.ru/maps, yandex.ru/pogoda) with the section.</summary>
    private static string Address(string url) => UrlUtil.HostOf(url) + new Uri(url).AbsolutePath.TrimEnd('/');

    internal static IEnumerable<string> Urls => All.Select(e => e.Url);
    /// <summary>Icons taken from a direct URL.</summary>
    internal static IEnumerable<(string Title, string Url)> Icons => All.Where(e => e.Icon != null).Select(e => (e.Title, e.Icon!));
}

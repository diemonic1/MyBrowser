using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Вкладки другого профиля в окнах открытого (docs/ARCHITECTURE.md, п. 72): страница живёт в движке и данных своего профиля (OtherProfile),
// окно остаётся окном открытого. Пока такая вкладка на экране, загрузки — её профиля, а кнопок расширений нет.
public sealed partial class MainWindow
{
    /// <summary>Владелец открытой в окне страницы, если это вкладка другого профиля.</summary>
    private TabContext? ActiveOther => _active is { IsSettings: false, Context: { Other: not null } context } ? context : null;

    /// <summary>Вкладка держит своего владельца, пока её не закроют (<see cref="RemoveTab"/>): другой профиль, а в обычном окне — и сессию инкогнито.</summary>
    private void Hold(BrowserTab tab)
    {
        if (tab.Context.Other is { } other) other.Enter(tab);
        else if (tab.Context.IsIncognito && !IsIncognito) IncognitoSession.Enter(tab);
    }

    /// <summary>Открывает адрес вкладкой этого профиля в обычном окне и показывает её; профиль — сам открытый: обычной вкладкой.</summary>
    /// <param name="after">После какой вкладки; null или она в другом окне — после открытой.</param>
    private void OpenInOtherProfile(string url, ProfileInfo profile, BrowserTab? after = null)
    {
        if (App.IsExiting || App.IsSwitching || Session.Profile == null) return;
        if (IsIncognito || _closed) // в окне инкогнито вкладкам профилей не место
        {
            if (Focused is not { IsIncognito: false, _closed: false } window) return;
            window.BringToFront();
            window.OpenInOtherProfile(url, profile);
            return;
        }
        if (after is not { Removed: false } || after.Owner != this) after = null;
        if (profile == Session.Profile)
        {
            OpenTab(url, WindowContext, activate: true, after: after);
            return;
        }
        var seat = new object(); // держит профиль, пока у него нет ни одной вкладки
        if (OtherProfiles.Enter(profile, seat) is not { } context) return;
        try { OpenTab(url, context, activate: true, after: after); }
        finally { context.Other!.Leave(seat); }
    }

    /// <summary>Закрывает вкладки этого владельца во всех окнах.</summary>
    internal static void CloseTabsOf(TabContext context)
    {
        foreach (var w in All.ToList())
            foreach (var tab in w._strip.Tabs.Where(t => t.Context == context).OrderBy(t => t == w._active).ToList()) // открытая — последней: иначе открывались бы её соседки
                try { w.CloseTabNow(tab); }
                catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Движок другого профиля упал: его вкладки открываются заново, каждая на своём месте. Остальные не трогаются.</summary>
    internal static void MoveOther(TabContext dead, TabContext next)
    {
        foreach (var w in All.Where(w => !w._closed && !w.IsIncognito).ToList())
            try { w.MoveTabsToSession(dead, next); }
            catch (Exception ex) { Journal.Log(ex); }
        Session.SaveSoon();
    }

    internal static void SayOtherBroken(TabContext context) => _ = HostFor(context)?._dialogs.ForPage().Info("Браузерный движок не работает",
        "У профиля «" + context.Name + "» он несколько раз подряд завершился с ошибкой. Закройте вкладки этого профиля и откройте снова.");

    // ───────────────────────────── меню ссылки ─────────────────────────────

    /// <summary>«Открыть в другом профиле»: все профили, кроме того, чья страница. Других нет — null.</summary>
    /// <param name="open">Открыть в профиле; зовётся уже из потока интерфейса, не изнутри события движка.</param>
    private CoreWebView2ContextMenuItem? OtherProfilesItem(CoreWebView2 cw, TabContext page, Action<ProfileInfo> open)
    {
        var current = page.Profile ?? Session.Profile;
        var profiles = Session.Config.Profiles.Where(p => p != current).ToList();
        if (profiles.Count == 0 || Session.Profile == null) return null;
        var menu = PageMenu.Item(cw, "Открыть в другом профиле", CoreWebView2ContextMenuItemKind.Submenu);
        foreach (var p in profiles)
        {
            var can = p == Session.Profile || OtherProfileTabs.CanOpen(p, Session.Profile);
            var item = PageMenu.Item(cw, p.Name.Replace("&", "&&") + (can ? "" : " — с паролем, пока недоступен"), CoreWebView2ContextMenuItemKind.Command,
                () => ProfileBadge.Create(p, 16));
            item.IsEnabled = can;
            if (can)
                item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    try { open(p); }
                    catch (Exception ex) { Journal.Log(ex); }
                });
            menu.Children.Add(item);
        }
        return menu;
    }
}

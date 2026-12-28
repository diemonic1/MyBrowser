using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Вкладки другого профиля в окнах открытого (docs/ARCHITECTURE.md, п. 72; его собственные окна — MainWindow.ProfileWindow.cs): страница живёт в движке и данных своего профиля (OtherProfile),
// окно остаётся окном открытого. Пока такая вкладка на экране, загрузки — её профиля, а кнопок расширений нет.
public sealed partial class MainWindow
{
    /// <summary>Владелец открытой в окне страницы, если это страница другого профиля (в его собственном окне — любая, и стартовая).</summary>
    private TabContext? ActiveOther => _active is { IsSettings: false, Context: { Other: not null } context } ? context : IsOther ? _owner : null;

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
        if (IsOther && !_closed && WindowContext.Profile == profile) // окно этого же профиля
        {
            OpenTab(url, WindowContext, activate: true, after: after is { Removed: false } && after.Owner == this ? after : null);
            return;
        }
        if (!IsRegular || _closed) // в окне инкогнито вкладкам профилей не место, а в окне другого профиля — только его вкладкам
        {
            if (Focused is not { IsRegular: true, _closed: false } window) return;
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
        if (OtherProfiles.Enter(profile, seat) is not { } context)
        {
            if (profile.HasPassword) _ = UnlockAndOpenAsync(url, profile, after, seat);
            return;
        }
        try { OpenTab(url, context, activate: true, after: after); }
        finally { context.Other!.Leave(seat); }
    }

    /// <summary>То же с профилем, чей пароль ещё не вводили: сначала пароль, потом вкладка — сразу, пока данные распаковываются.</summary>
    private async Task UnlockAndOpenAsync(string url, ProfileInfo profile, BrowserTab? after, object seat)
    {
        try
        {
            if (await OtherProfiles.UnlockAsync(profile, seat) is not { Other: { } other } context) return;
            try
            {
                // Пока вводили пароль, окно могли закрыть, а программу — попросить выйти: тогда профиль просто запечатается.
                var window = _closed ? Focused is { _closed: false } w ? w : Primary : this;
                if (App.IsExiting || context.IsClosed || window is not { _closed: false }) return;
                window.OpenTab(url, context, activate: true, after: after is { Removed: false } && after.Owner == window ? after : null);
            }
            finally { other.Leave(seat); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Владельца этой страницы можно назвать в общих настройках: у инкогнито и профиля с паролем адрес сайта там остаться не должен.</summary>
    private static bool KeepsAddresses(TabContext context) =>
        context.Kind != PageOwnerKind.Incognito && (context.Other is not { } other || OtherProfileTabs.CanRemember(other.Profile));

    /// <summary>Изменился ход распаковки этого профиля — обновить окна, где его вкладка на экране.</summary>
    internal static void UpdateLoadingOf(TabContext context)
    {
        foreach (var w in All.Where(w => w._active?.Context == context || w._owner == context).ToList()) w.UpdateLoading();
    }

    /// <summary>Закрывает окна этого владельца и его вкладки во всех остальных.</summary>
    internal static void CloseTabsOf(TabContext context)
    {
        CloseWindows(WindowsOf(context));
        foreach (var w in All.ToList())
            foreach (var tab in w._strip.Tabs.Where(t => t.Context == context).OrderBy(t => t == w._active).ToList()) // открытая — последней: иначе открывались бы её соседки
                try { w.CloseTabNow(tab); }
                catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Движок другого профиля упал: его окна и вкладки открываются заново, каждая на своём месте. Остальные не трогаются.</summary>
    internal static void MoveOther(TabContext dead, TabContext next)
    {
        foreach (var w in All.Where(w => !w._closed && (w.IsRegular || w._owner == dead)).ToList())
            try
            {
                if (w.IsRegular) w.MoveTabsToSession(dead, next);
                else w.MoveToSession(next);
            }
            catch (Exception ex) { Journal.Log(ex); }
        Session.SaveSoon();
    }

    internal static void SayOtherBroken(TabContext context, bool closed) => _ = HostFor(context)?._dialogs.ForPage().Info(L.T("app.engine_dead_title"),
        closed ? L.T("app.engine_dead_profile_closed_text", ("name", context.Name)) : L.T("app.engine_dead_profile_text", ("name", context.Name)));

    // ───────────────────────────── меню ссылки ─────────────────────────────

    /// <summary>«Открыть в другом профиле»: все профили, кроме того, чья страница. Других нет — null.</summary>
    /// <param name="open">Открыть в профиле; зовётся уже из потока интерфейса, не изнутри события движка.</param>
    private CoreWebView2ContextMenuItem? OtherProfilesItem(CoreWebView2 cw, TabContext page, Action<ProfileInfo> open)
    {
        var current = page.Profile ?? Session.Profile;
        var profiles = Session.Config.Profiles.Where(p => p != current).ToList();
        if (profiles.Count == 0 || Session.Profile == null) return null;
        var menu = PageMenu.Item(cw, L.T("page_menu.open_in_other_profile"), CoreWebView2ContextMenuItemKind.Submenu);
        foreach (var p in profiles)
        {
            // Замок — пароль ещё спросят: у открытого в окне и у того, чья вкладка уже есть, его нет.
            var locked = p.HasPassword && p != Session.Profile && !OtherProfiles.IsUnlocked(p.Id);
            var item = PageMenu.Item(cw, p.Name.Replace("&", "&&"), CoreWebView2ContextMenuItemKind.Command, () => ProfileBadge.Create(p, 16), locked);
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

namespace MyBrowser.Next;

/// <summary>App menu (right click on an icon on either panel): the same items as in the WPF version.</summary>
public static class AppMenu
{
    /// <summary>The menu is open: the panel and the "⋯" list do not hide meanwhile.</summary>
    public static bool IsOpen { get; private set; }

    /// <summary>Menu at the cursor (<paramref name="at"/> is a point in the icon), as in the WPF version; at the screen edge it does not go past it.</summary>
    public static void Show(Site site, Microsoft.UI.Xaml.FrameworkElement anchor, Windows.Foundation.Point at)
    {
        Hint.HideNow();
        var items = new List<Look.MenuItem>
        {
            new(L.T("common.reload"), false, () => site.View?.Reload()) { Enabled = site.IsAlive },
            site.IsAlive
                ? new(L.T("app_menu.unload"), false, () => Unload(site))
                    { Tip = L.T("app_menu.unload_tip") }
                : new(L.T("app_menu.load"), false, () => Apps.Edge?.Preload(site))
                    { Tip = L.T("app_menu.load_tip") },
            Look.MenuItem.Separator,
            new(L.T("app_menu.preload"), site.Preload, () =>
            {
                site.Preload = !site.Preload;
                if (site.Preload) Apps.Edge?.Preload(site);
            }) { Tip = L.T("app_menu.preload_tip") },
            new(L.T("app_menu.keep_alive"), site.KeepAlive, () => site.KeepAlive = !site.KeepAlive)
                { Tip = L.T("app_menu.keep_alive_tip") },
            new(L.T("app_menu.extra"), site.IsExtra, () => Apps.SetExtra(site, !site.IsExtra)),
            Look.MenuItem.Separator,
            new(L.T("app_menu.remove"), false, () => Apps.Remove(site)),
        };
        var flyout = Look.Menu(items, () => IsOpen = false);
        IsOpen = true;
        flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = at,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft,
        });
    }

    private static void Unload(Site site)
    {
        Apps.Edge?.Release(site);
        site.Unload();
    }
}

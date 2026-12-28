namespace MyBrowser.Next;

/// <summary>Меню приложения (правая кнопка по иконке на любой панели): те же пункты, что в WPF-версии.</summary>
public static class AppMenu
{
    /// <summary>Меню открыто: панель и список «⋯» в это время не прячутся.</summary>
    public static bool IsOpen { get; private set; }

    /// <summary>Меню у курсора (<paramref name="at"/> — точка в иконке), как в WPF-версии; у края экрана оно не уходит за него.</summary>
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

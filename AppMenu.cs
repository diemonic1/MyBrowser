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
            new("Обновить", false, () => site.View?.Reload()) { Enabled = site.IsAlive },
            site.IsAlive
                ? new("Выгрузить из памяти", false, () => Unload(site))
                    { Tip = "Страница приложения закроется и освободит память; при следующем открытии загрузится заново" }
                : new("Загрузить в память", false, () => Apps.Edge?.Preload(site))
                    { Tip = "Приложение загрузится в фоне и будет готово, когда его откроют" },
            Look.MenuItem.Separator,
            new("Загружать в память сразу", site.Preload, () =>
            {
                site.Preload = !site.Preload;
                if (site.Preload) Apps.Edge?.Preload(site);
            }) { Tip = "Приложение загружается в фоне сразу при запуске браузера" },
            new("Держать в памяти постоянно", site.KeepAlive, () => site.KeepAlive = !site.KeepAlive)
                { Tip = "Не выгружать приложение, когда закрывается его попап" },
            new("Дополнительное (за «⋯»)", site.IsExtra, () => Apps.SetExtra(site, !site.IsExtra)),
            Look.MenuItem.Separator,
            new("Удалить с панелей", false, () => Apps.Remove(site)),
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

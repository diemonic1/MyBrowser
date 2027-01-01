using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;

namespace MyBrowser.Next;

/// <summary>
/// The "Site permissions" section: what each site was allowed or forbidden (<see cref="SitePermission"/>), notifications included: those are also in their own section.
/// The engine holds the answers of this device; only the ones about notifications are synced (<see cref="NotifyPermission"/>), so they cannot be reset, only changed.
/// </summary>
public sealed partial class SettingsPage
{
    private List<SitePermission.Saved>? _permissions;
    private Dictionary<string, ImageSource> _permissionIcons = new(StringComparer.OrdinalIgnoreCase);
    private bool _permissionsLoading;

    private void BuildSitePermissions()
    {
        if (_permissions is not { Count: > 0 } all) Note(L.T("settings.site_permissions.none"));
        else
        {
            Note(L.T("settings.site_permissions.note"));
            foreach (var site in all.GroupBy(p => p.Origin)) Add(PermissionCard(site.Key, [.. site]), UrlUtil.SiteName(site.Key) + " " + string.Join(" ", site.Select(p => p.Name)));
        }
        LoadPermissions();
    }

    /// <summary>The engine gives the answers later than the page is built. Redraws only if they changed, otherwise every redraw would cause another.</summary>
    private async void LoadPermissions()
    {
        if (_permissionsLoading || Host == null) return;
        _permissionsLoading = true;
        try
        {
            if (await Host.SiteDataViewAsync() is not { } view) return;
            var saved = await SitePermission.LoadAsync(view);
            if (_permissions != null ? saved.SequenceEqual(_permissions) : saved.Count == 0) return;
            _permissionIcons = await SavedIconsAsync(Host.Files, saved.Select(p => UrlUtil.HostOf(p.Origin)).Distinct().ToList());
            _permissions = saved;
            Rebuild();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _permissionsLoading = false; }
    }

    /// <param name="allowed">null: forget the answer, the site will ask again.</param>
    private async void SetPermission(SitePermission.Saved permission, bool? allowed)
    {
        try
        {
            if (Host == null) return;
            if (permission.Kind == Kind.Notifications) await Host.SetNotifySiteAsync(permission.Origin, allowed == true);
            else if (await Host.SiteDataViewAsync() is { } view) await SitePermission.ChangeAsync(view, permission, allowed);
        }
        catch (Exception ex) { Journal.Log(ex); }
        LoadPermissions(); // shows what the engine really saved
    }

    private Border PermissionCard(string origin, List<SitePermission.Saved> permissions)
    {
        var name = UrlUtil.SiteName(origin);
        var head = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var host = UrlUtil.HostOf(origin);
        head.Children.Add(SitePicture(host.Length > 0 ? host : name, _permissionIcons));
        var title = RowTitle(name);
        title.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(title, 1);
        head.Children.Add(title);

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(head);
        foreach (var permission in permissions)
        {
            var line = new Grid { ColumnSpacing = 10, Margin = new Thickness(40, 0, 0, 0) };
            for (var i = 0; i < 4; i++)
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : i == 3 ? new GridLength(30) : GridLength.Auto });
            void Put(FrameworkElement e, int column)
            {
                e.VerticalAlignment = VerticalAlignment.Center;
                SetColumn(e, column);
                line.Children.Add(e);
            }
            Put(SitePermissionCard.Icon(permission.Icon, Look.Muted), 0);
            Put(new TextBlock { Text = permission.Name, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont }, 1);
            Put(ChipPanel(permission.Allowed, v => SetPermission(permission, v),
                (true, L.T("settings.notifications.site_allowed")), (false, L.T("settings.notifications.site_blocked"))), 2);
            if (permission.Kind != Kind.Notifications)
            {
                var reset = Look.IconButton("\uE711", 30, 30, 10, "", () => SetPermission(permission, null), Look.Muted);
                Tip(reset, L.T("settings.site_permissions.reset_tip"));
                Put(reset, 3);
            }
            stack.Children.Add(line);
        }
        return RowFrame(stack);
    }
}

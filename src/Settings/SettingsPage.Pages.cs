using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Settings sections (port of SettingsView.xaml.cs of the WPF version). "Site data" is a separate step (needs the engine of the settings page).
public sealed partial class SettingsPage
{
    private static readonly string[] PanelColors = { "#000000", "#101114", "#1B1B1F", "#1A2233", "#24182E", "#132620", "#F2F2F5" };
    private static readonly string[] MarkColors = { "#FFFFFF", "#FFD6F0", "#3E8BFF", "#30A46C", "#FF8A00", "#E5484D", "#8E4EC6" };
    private static readonly string[] FrameColors = { "#202024", "#242630", "#111111", "#000000", "#1B1B1F", "#202124", "#1A2233", "#24182E", "#132620", "#2B2B2B" };
    private static readonly string[] BadgeColors = { "#E5484D", "#FF8A00", "#30A46C", "#3E8BFF", "#8E4EC6", "#FFFFFF" };
    private static readonly string[] TabTextColors = { "#DDDDDD", "#FFFFFF", "#BBBBBB", "#A0A0A0", "#888888", "#6E6E6E" };
    private static readonly string[] TabActiveColors = { "#26FFFFFF", "#1AFFFFFF", "#59FFFFFF", "#3E8BFF", "#30A46C", "#8E4EC6", "#E5484D", "#FFD6F0", "#FFFFFF" };
    private static readonly string[] AccentPresets = { "#FFD6F0", "#C8FF57", "#7C6AFF", "#FF57C8", "#FF9F43", "#57B8FF", "#FF5757", "#57FFD4", "#FFFFFF", "#FFEC57", "#888888" };

    // ───────────────────────────── General ─────────────────────────────

    private void BuildGeneral()
    {
        var s = _settings;
        LanguageRow();
        DefaultBrowserRow();
        Switch(L.T("settings.general.start_in_tray"), L.T("settings.general.start_in_tray_hint"),
            s.StartInTray, v => s.StartInTray = v);
        Chips(L.T("settings.general.close_button"), L.T("settings.general.close_button_hint"),
            s.CloseToTray, v => s.CloseToTray = v,
            (false, L.T("settings.general.close_button_exits")), (true, L.T("settings.general.close_button_to_tray")));
        Switch(L.T("settings.general.hide_tray_icon"), L.T("settings.general.hide_tray_icon_hint"), s.HideTrayIcon, v => s.HideTrayIcon = v);
        Switch(L.T("settings.general.hardware_acceleration"), L.T("settings.general.hardware_acceleration_hint"),
            s.HardwareAcceleration, v => s.HardwareAcceleration = v);
        Switch(L.T("settings.general.error_reports"), L.T("settings.general.error_reports_hint", ("what", ErrorConsent.What)),
            Session.Config.ErrorReports == true, ErrorConsent.Set);

        Group(L.T("settings.data.group"));
        Row(L.T("settings.data.all_in_one_file"),
            L.T("settings.data.all_in_one_file_hint"),
            Line(Button(L.T("common.export_ellipsis"), () => Host?.ExportData()), Button(L.T("common.import_ellipsis"), () => Host?.ImportData())), L.T("settings.search_words.export_import"));
        ButtonRow(L.T("settings.data.folder"), L.T("settings.data.folder_hint"), L.T("common.open"), () => Host?.OpenDataFolder());
        ButtonRow(L.T("settings.data.reload_apps"), L.T("settings.data.reload_apps_hint"), L.T("settings.data.reload_apps_button"), () => Host?.ReloadAllApps());
    }

    /// <summary>"Language": "System default" and all languages that have a file in the Locales folder. Changes after the program restarts.
    /// The translation icon and the flag are for those who cannot read the current language, for example after switching to it by accident.</summary>
    private void LanguageRow()
    {
        const string translation = "\uF2B7"; // the same as on the page translation button
        static FrameworkElement? Flag(string code) => L.Flag(L.Resolve(code)) is { } file
            ? new Image { Source = new BitmapImage(new Uri(file)), Width = 22, Height = 22 } : null;
        var languages = L.All().ToList();
        var options = languages.Prepend((Code: L.Auto, Name: L.T("settings.general.language_auto"))).ToList();
        // The chosen language's file is gone: "system default" applies, and the choice waits until the file returns.
        string Current() => options.FirstOrDefault(o => o.Code.Equals(L.Setting, StringComparison.OrdinalIgnoreCase)).Code ?? L.Auto;
        string Caption() => options.First(o => o.Code == Current()).Name + "  ▾";
        FrameworkElement button = null!;
        button = DialogHost.ButtonOf(Caption(), false, () => Look.Menu(options.Select(o => new Look.MenuItem(o.Name, o.Code == Current(), async () =>
        {
            if (o.Code == Current()) return;
            try { L.Setting = o.Code; }
            catch (Exception ex) { Journal.Log(ex); return; }
            Rebuild();
            if (L.Resolve(o.Code) == L.Code || Host == null) return;
            if (await Host.Dialogs.Ask(L.T("settings.general.language_restart_title"), L.T("settings.general.language_restart_text"), 440,
                    L.T("settings.general.language_restart_button"), L.T("settings.general.language_later_button")) == 0) Program.Restart();
        })
        {
            Glyph = translation, // when there is no flag, and for "System default"
            Icon = o.Code == L.Auto ? null : Flag(o.Code),
        })).ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }), Flag(Current()));
        Row(L.T("settings.general.language"), L.Resolve(L.Setting) == L.Code ? L.T("settings.general.language_hint") : L.T("settings.general.language_pending_hint"),
            button, L.T("settings.search_words.language") + " " + string.Join(" ", languages.Select(l => l.Name)), translation);
    }

    // ───────────────────────────── Updates ─────────────────────────────

    private void BuildUpdates()
    {
        Switch(L.T("settings.updates.check_at_start"), L.T("settings.updates.check_at_start_hint"), Session.Config.CheckUpdates, v =>
        {
            Session.Config.CheckUpdates = v;
            Session.SaveSoon();
        });
        ButtonRow(L.T("app.version", ("version", ErrorConsent.Version)), L.T("settings.updates.check_now_hint"), L.T("settings.updates.check_now_button"),
            () => { if (Host != null) _ = Updater.CheckNowAsync(Host.Dialogs); });
    }

    // ───────────────────────────── Power saving mode ─────────────────────────────

    private void BuildEco()
    {
        var s = _settings;
        Switch(L.T("settings.section.eco"), L.T("settings.eco.mode_hint"), s.EcoMode, v => { s.EcoMode = v; UpdateNav(); });
        SitesRow(L.T("settings.eco.except"), L.T("settings.eco.except_hint"), () => s.EcoExcept, v => s.EcoExcept = v);

        Group(L.T("settings.eco.what_group"));
        Note(L.T("settings.eco.what_tabs"));
        Note(L.T("settings.eco.what_background"));
        Note(L.T("settings.eco.what_look"));
        Group(L.T("settings.eco.stays_group"));
        Note(L.T("settings.eco.stays"));
    }

    // ───────────────────────────── Links from apps ─────────────────────────────

    private void BuildLinks()
    {
        var s = _settings;
        Chips(L.T("settings.links.from_sidebar_app"), L.T("settings.links.from_sidebar_app_hint"),
            s.SidebarLinks, v => s.SidebarLinks = v,
            (LinkTarget.Internal, L.T("settings.links.in_this_browser")), (LinkTarget.External, L.T("settings.links.in_external_browser")));
        Chips(L.T("settings.links.from_edge_app"), L.T("settings.links.from_edge_app_hint"),
            s.EdgeLinks, v => s.EdgeLinks = v,
            (LinkTarget.Internal, L.T("settings.links.in_this_browser")), (LinkTarget.External, L.T("settings.links.in_external_browser")));
    }

    // ───────────────────────────── App links ─────────────────────────────

    private void BuildAppLinks()
    {
        var links = MyBrowser.Next.Session.Ui.AppLinks;
        if (links.Count == 0) Note(L.T("settings.app_links.none"));
        foreach (var key in links.ToList())
        {
            var (site, scheme) = AppLinks.Describe(key);
            ButtonRow(site, L.T("settings.app_links.allowed_hint", ("scheme", scheme)), L.T("settings.app_links.ask_button"), () =>
            {
                links.Remove(key);
                Session.SaveSoon();
                Rebuild();
            });
        }
    }

    private bool _watchDefault;

    /// <summary>"Default browser": the user sets it on the Windows page; we open it and show the result.</summary>
    private void DefaultBrowserRow()
    {
        var missing = DefaultBrowser.Missing();
        var hint = missing.Count == 0
            ? L.T("settings.default_browser.is_default_hint")
            : missing.Count == DefaultBrowser.All.Count ? L.T("settings.default_browser.hint")
            : L.T("settings.default_browser.partly_hint", ("types", string.Join(", ", missing)));
        ButtonRow(L.T("settings.default_browser.title"), hint, missing.Count == 0 ? L.T("settings.default_browser.windows_settings_button") : L.T("settings.default_browser.make_default_button"), () =>
        {
            DefaultBrowser.Ask();
            if (_watchDefault || Host?.Owner is not { } owner) return;
            // Back from Windows settings: show the result.
            _watchDefault = true;
            var shown = string.Join(",", missing);
            owner.Activated += (_, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated) return;
                var now = string.Join(",", DefaultBrowser.Missing());
                if (now == shown) return;
                shown = now;
                RefreshPage();
            };
        });
    }

    // ───────────────────────────── Browser window ─────────────────────────────

    private void BuildWindow()
    {
        var s = _settings;
        Chips(L.T("settings.window.where"), L.T("settings.window.where_hint"),
            s.WindowMonitor, v => { s.WindowMonitor = v; Rebuild(); },
            (WindowMonitorMode.Primary, L.T("settings.window.where_primary")), (WindowMonitorMode.Remember, L.T("settings.window.where_remember")),
            (WindowMonitorMode.Specific, L.T("settings.window.where_specific")));
        if (s.WindowMonitor == WindowMonitorMode.Specific)
        {
            var monitors = MainWindow.NumberedMonitors();
            var options = monitors.Select((m, i) => (i + 1, m.IsPrimary
                ? L.T("settings.window.monitor_primary", ("number", i + 1), ("size", $"{m.Bounds.Width}×{m.Bounds.Height}")) : $"{i + 1}: {m.Bounds.Width}×{m.Bounds.Height}")).ToList();
            if (s.WindowMonitorNumber > monitors.Count) options.Add((s.WindowMonitorNumber, L.T("settings.window.monitor_missing", ("number", s.WindowMonitorNumber))));
            Chips(L.T("settings.window.monitor"), L.T("settings.window.monitor_hint"),
                s.WindowMonitorNumber, v => s.WindowMonitorNumber = v, options.ToArray());
        }
        Chips(L.T("settings.window.new_windows"), L.T("settings.window.new_windows_hint"),
            s.NewWindowsMaximized, v => s.NewWindowsMaximized = v,
            (true, L.T("settings.window.new_windows_maximized")), (false, L.T("settings.window.new_windows_normal")));
    }

    // ───────────────────────────── Start page (the tablo settings themselves are in SettingsPage.Start.cs) ─────────────────────────────

    private void BuildStartOpen()
    {
        var s = _settings;
        TextField(L.T("settings.start_tab.address"), L.T("settings.start_tab.address_hint"),
            s.StartUrl == UiSettings.DefaultStartUrl ? "" : s.StartUrl, "", v =>
            {
                if (v.Length == 0) { s.StartUrl = UiSettings.DefaultStartUrl; return true; }
                var url = UrlUtil.TryNormalizeSite(v);
                if (url == null) return false;
                s.StartUrl = url;
                return true;
            }, L.T("settings.start_tab.built_in"));
        Chips(L.T("settings.start_tab.count"), L.T("settings.start_tab.count_hint"),
            s.StartMode, v => s.StartMode = v,
            (StartTabMode.Single, L.T("settings.start_tab.count_single")), (StartTabMode.Multiple, L.T("settings.start_tab.count_multiple")));
        Switch(L.T("settings.start_tab.paste_image"), L.T("settings.start_tab.paste_image_hint"), s.PasteImageSearch, v => s.PasteImageSearch = v);
        Chips(L.T("settings.start_tab.image_engine"), L.T("settings.start_tab.image_engine_hint"), s.ImageSearchEngine, v => s.ImageSearchEngine = v,
            (ImageSearchEngine.Yandex, L.T("services.yandex_images")), (ImageSearchEngine.Google, "Google"));
    }

    // ───────────────────────────── Scrolling ─────────────────────────────

    private void BuildScroll()
    {
        var s = _settings;
        Switch(L.T("settings.scroll.smooth"), L.T("settings.scroll.smooth_hint"),
            s.WheelGlide, v => { s.WheelGlide = v; Rebuild(); });
        if (s.WheelGlide)
        {
            Slider(L.T("settings.scroll.smoothness"), L.T("settings.scroll.smoothness_hint"),
                30, 400, 5, s.WheelGlideMs, v => s.WheelGlideMs = v, v => L.T("units.milliseconds", ("value", $"{v:0}")));
            Slider(L.T("settings.scroll.step"), L.T("settings.scroll.step_hint"),
                0.5, 5, 0.1, s.WheelGlideStep, v => s.WheelGlideStep = v, v => $"×{v:0.0}");
            Slider(L.T("settings.scroll.acceleration"), L.T("settings.scroll.acceleration_hint"),
                1, 5, 0.1, s.WheelGlideAccel, v => s.WheelGlideAccel = v, v => v < 1.05 ? L.T("settings.scroll.acceleration_off") : L.T("settings.scroll.acceleration_up_to", ("value", $"{v:0.0}")));
            Switch(L.T("settings.scroll.sideways"), L.T("settings.scroll.sideways_hint"),
                s.WheelGlideHorizontal, v => s.WheelGlideHorizontal = v);
            SitesRow(L.T("settings.scroll.excluded_sites"), L.T("settings.scroll.excluded_sites_hint"), () => s.WheelGlideExcept, v => s.WheelGlideExcept = v);
        }
        ButtonRow(L.T("settings.scroll.reset"), L.T("settings.scroll.reset_hint"),
            L.T("common.reset"), () =>
            {
                _settings.ResetWheelGlide();
                Rebuild();
                Notify();
            });
    }

    /// <summary>A list of sites (exceptions): comma-separated addresses, a pasted link is reduced to the site itself.</summary>
    private void SitesRow(string title, string hint, Func<string> get, Action<string> set)
    {
        var page = _buildPage;
        var box = Box(get(), 300);
        box.PlaceholderText = "example.com, maps.example.com";
        void Apply()
        {
            var sites = box.Text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Uri.TryCreate(x.Contains("://") ? x : "https://" + x, UriKind.Absolute, out var u) ? u.Host : "")
                .Select(h => h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h)
                .Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
            box.Text = string.Join(", ", sites);
            if (box.Text == get()) return;
            set(box.Text);
            Notify(page);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Apply(); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape) { box.Text = get(); e.Handled = true; }
        };
        box.LostFocus += (_, _) => Apply();
        Row(title, hint, box, L.T("settings.search_words.excluded_sites"));
    }

    // ───────────────────────────── Appearance ─────────────────────────────

    private void BuildLook()
    {
        var s = _settings;
        Group(L.T("settings.look.glass"));
        Switch(L.T("settings.look.glass"), L.T("settings.look.glass_hint"), s.GlassPopups, v => { s.GlassPopups = v; Rebuild(); });
        if (s.GlassPopups)
            Slider(L.T("settings.look.glass_strength"), L.T("settings.look.glass_strength_hint"),
                0, 100, 1, s.GlassStrength, v => s.GlassStrength = v, v => $"{v:0}%");

        Group(L.T("settings.look.colors_group"));
        ColorRow(L.T("settings.look.accent"), L.T("settings.look.accent_hint"), AccentPresets, () => s.AccentColor, v => s.AccentColor = v);
        Slider(L.T("settings.look.panel_tint"), L.T("settings.look.panel_tint_hint"),
            0, 100, 1, s.SidebarTint * 100, v => s.SidebarTint = v / 100, v => v < 1 ? L.T("settings.look.panel_tint_off") : $"{v:0}%");
        ColorRow(L.T("settings.look.frame_color"), L.T("settings.look.frame_color_hint"),
            FrameColors, () => s.FrameColor, v => s.FrameColor = v);
        Chips(L.T("settings.look.loaded_app"), L.T("settings.look.loaded_app_hint"), s.LoadedStyle, v => s.LoadedStyle = v,
            (LoadedStyle.Bar, L.T("settings.look.loaded_app_bar")), (LoadedStyle.Dim, L.T("settings.look.loaded_app_dim")));

        Group(L.T("settings.look.active_group"));
        Chips(L.T("settings.look.active_app"), L.T("settings.look.active_app_hint"), s.ActiveStyle, v => { s.ActiveStyle = v; Rebuild(); },
            (ActiveStyle.Bar, L.T("settings.look.active_app_bar")), (ActiveStyle.Backdrop, L.T("settings.look.active_app_backdrop")), (ActiveStyle.None, L.T("settings.look.active_app_none")));
        if (s.ActiveStyle == ActiveStyle.Bar)
        {
            ColorRow(L.T("settings.look.active_bar_color"), L.T("settings.look.active_bar_color_hint"), MarkColors, () => s.ActiveBarColor, v => s.ActiveBarColor = v);
            Slider(L.T("settings.look.active_bar_length"), L.T("settings.look.active_bar_length_hint"),
                4, 40, 1, s.ActiveBarLength, v => s.ActiveBarLength = v, v => $"{v:0}");
        }
        else if (s.ActiveStyle == ActiveStyle.Backdrop)
        {
            ColorRow(L.T("settings.look.backdrop_color"), L.T("settings.look.backdrop_color_hint"), MarkColors, () => s.ActiveBackdropColor, v => s.ActiveBackdropColor = v);
            Slider(L.T("settings.look.backdrop_opacity"), L.T("settings.look.backdrop_opacity_hint"),
                5, 100, 1, s.ActiveBackdropOpacity * 100, v => s.ActiveBackdropOpacity = v / 100, v => $"{v:0}%");
            Slider(L.T("settings.look.backdrop_size"), L.T("settings.look.backdrop_size_hint"),
                50, 160, 1, s.ActiveBackdropSize, v => s.ActiveBackdropSize = v, v => $"{v:0}%");
        }
    }

    // ───────────────────────────── Profiles ─────────────────────────────

    private void BuildProfiles()
    {
        if (Host == null) return;
        var s = _settings;
        Row(L.T("profiles.new_title"), L.T("settings.profiles.new_hint"),
            Button(L.T("settings.profiles.add_button"), () => { Host.AddProfile(); }, primary: true), L.T("settings.profiles.add_button"));

        Group(L.T("settings.section.profiles"));
        foreach (var p in Host.Profiles.ToList()) ProfileRow(p);
        Note(L.T("settings.profiles.about_note"));

        Group(L.T("settings.profiles.quick_switch"));
        HotkeyRow(L.T("settings.profiles.to_main"), L.T("settings.profiles.to_main_hint"),
            s.ProfileHotkey, UiSettings.DefaultProfileHotkey, v => { s.ProfileHotkey = v; Notify(); });
    }

    private void ProfileRow(ProfileInfo p)
    {
        var host = Host!;
        var avatar = new HandGrid { Width = 30, Height = 30, Background = Look.Brush(Colors.Transparent) };
        var colorFace = new Border { CornerRadius = new CornerRadius(5), BorderBrush = Look.Brush(Color.FromArgb(0x44, 255, 255, 255)), BorderThickness = new Thickness(1) };
        void Paint()
        {
            avatar.Children.Clear();
            avatar.Children.Add(ProfileBadge.Create(p, 30));
            colorFace.Background = Look.Brush(ColorText.Parse(ProfileColor.Of(p), Colors.Gray));
        }
        Paint();
        avatar.Tapped += (_, _) => host.ChangeProfileAvatar(p);

        var flags = new List<string>();
        if (p.IsDefault) flags.Add(L.T("settings.profiles.flag_main"));
        if (p == host.CurrentProfile) flags.Add(L.T("settings.profiles.flag_open_now"));
        if (p.HasPassword) flags.Add(L.T("settings.profiles.flag_encrypted"));
        if (host.IsProfileBusy(p)) flags.Add(L.T("settings.profiles.flag_saving"));
        if (p.NotifyInBackground) flags.Add(L.T("settings.profiles.flag_background_notifications"));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var colorCell = new HandGrid { Width = 26, Height = 26, Padding = new Thickness(2), Background = Look.Brush(Colors.Transparent), VerticalAlignment = VerticalAlignment.Center };
        colorCell.Children.Add(colorFace);
        Tip(colorCell, L.T("settings.profiles.color_tip"));
        colorCell.Tapped += (_, e) =>
        {
            e.Handled = true;
            Hint.HideNow();
            // "Cancel" in the palette restores the shown color: if it was the default, that does not make it chosen.
            var (chosen, shown) = (p.Color, ProfileColor.Of(p));
            ShowPalette(colorCell, shown, false, v =>
            {
                host.SetProfileColor(p, v == shown ? chosen : v);
                Paint();
            });
        };
        buttons.Children.Add(colorCell);
        Action? rename = null;
        if (p != host.CurrentProfile)
        {
            var open = Button(L.T("common.open"), () => host.SwitchProfile(p));
            buttons.Children.Add(open);
        }
        Grid? more = null;
        more = SmallIcon("", L.T("common.more"), () =>
        {
            var items = new List<Look.MenuItem>
            {
                new(L.T("common.rename"), false, () => rename?.Invoke()),
                new(L.T("settings.profiles.change_avatar_menu"), false, () => host.ChangeProfileAvatar(p)),
            };
            if (System.IO.File.Exists(ProfileStore.AvatarPath(p.Id)))
                items.Add(new(L.T("settings.profiles.remove_avatar"), false, () => host.RemoveProfileAvatar(p)));
            if (p.Color != null)
                items.Add(new(L.T("settings.profiles.reset_color"), false, () =>
                {
                    host.SetProfileColor(p, null);
                    Paint();
                }));
            if (!p.HasPassword)
            {
                items.Add(Look.MenuItem.Separator);
                items.Add(new(L.T("settings.profiles.background_notifications"), p.NotifyInBackground, () => host.SetProfileBackgroundNotify(p, !p.NotifyInBackground))
                {
                    Tip = L.T("settings.profiles.background_notifications_tip"),
                });
            }
            if (!p.IsDefault)
            {
                items.Add(Look.MenuItem.Separator);
                if (p.HasPassword)
                {
                    items.Add(new(L.T("settings.profiles.change_password"), false, () => host.SetProfilePassword(p)));
                    items.Add(new(L.T("settings.profiles.remove_password"), false, () => host.RemoveProfilePassword(p)));
                }
                else items.Add(new(L.T("settings.profiles.set_password"), false, () => host.SetProfilePassword(p)));
                items.Add(Look.MenuItem.Separator);
                items.Add(new(L.T("settings.profiles.delete"), false, () => host.DeleteProfile(p)));
            }
            Look.Menu(items).ShowAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        buttons.Children.Add(more);
        Tip(avatar, L.T("settings.profiles.change_avatar"));
        Add(ListRow(avatar, p.Name, flags.Count > 0 ? string.Join(" · ", flags) : L.T("settings.profiles.flag_no_password"), name => host.RenameProfile(p, name), buttons, p.Name,
                start => rename = start),
            p.Name + " " + L.T("settings.search_words.profile_color") + " " + string.Join(" ", flags));
    }

    // ───────────────────────────── Apps ─────────────────────────────

    private void BuildApps()
    {
        if (Host == null) return;
        Row(L.T("common.add"), L.T("settings.apps.add_hint"),
            Line(Button(L.T("settings.apps.add_button"), () => _ = AddAppAsync(false), primary: true), Button(L.T("settings.apps.add_extra_button"), () => _ = AddAppAsync(true))),
            L.T("settings.apps.add_button"));

        Group(L.T("settings.apps.main_group"));
        if (Host.MainApps.Count == 0) Note(L.T("settings.apps.main_empty"));
        foreach (var site in Host.MainApps.ToList()) AppRow(site);

        Group(L.T("settings.apps.extra_group"));
        if (Host.ExtraApps.Count == 0)
            Note(L.T("settings.apps.extra_empty"));
        foreach (var site in Host.ExtraApps.ToList()) AppRow(site);
    }

    private async Task AddAppAsync(bool extra)
    {
        if (Host == null) return;
        await Host.AddApp(extra);
        Rebuild();
    }

    private void AppRow(Site site)
    {
        var host = Host!;
        FrameworkElement icon = site.Icon != null
            ? new Image { Source = site.Icon, Width = 26, Height = 26 }
            : new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Look.Brush(site.LetterColor),
                Child = new TextBlock
                {
                    Text = site.Letter, Foreground = Look.Brush(Colors.White), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
        var flags = new List<string>();
        if (site.Preload) flags.Add(L.T("settings.apps.flag_preload"));
        if (site.KeepAlive) flags.Add(L.T("settings.apps.flag_keep_alive"));
        if (site.IsAlive) flags.Add(L.T("settings.apps.flag_loaded"));
        var list = site.IsExtra ? host.ExtraApps : host.MainApps;
        var index = list.ToList().IndexOf(site);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Action? rename = null;
        buttons.Children.Add(SmallIcon("", L.T("common.move_up"), () => { host.MoveApp(site, -1); Rebuild(); }, index > 0));
        buttons.Children.Add(SmallIcon("", L.T("common.move_down"), () => { host.MoveApp(site, 1); Rebuild(); }, index < list.Count - 1));
        Grid? more = null;
        more = SmallIcon("", L.T("common.more"), () =>
        {
            var items = new List<Look.MenuItem>
            {
                new(L.T("common.rename"), false, () => rename?.Invoke()),
                Look.MenuItem.Separator,
                new(L.T("app_menu.preload"), site.Preload, () => { site.Preload = !site.Preload; host.AppPreloadChanged(site); Rebuild(); }),
                new(L.T("app_menu.keep_alive"), site.KeepAlive, () => { site.KeepAlive = !site.KeepAlive; Rebuild(); }),
                Look.MenuItem.Separator,
                new(site.IsExtra ? L.T("settings.apps.move_to_main") : L.T("settings.apps.move_to_extra"), false, () => { host.SetExtra(site, !site.IsExtra); Rebuild(); }),
                new(L.T("app_menu.remove"), false, () => { host.RemoveApp(site); Rebuild(); }),
            };
            Look.Menu(items).ShowAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        buttons.Children.Add(more);
        Add(ListRow(icon, site.Name, UrlUtil.HostOf(site.StartUrl) + (flags.Count > 0 ? " · " + string.Join(", ", flags) : ""),
            name => host.RenameApp(site, name), buttons, site.Name, start => rename = start), site.Name + " " + site.StartUrl);
    }

    // ───────────────────────────── Sidebar, popup, edge panel ─────────────────────────────

    private void BuildSidebar()
    {
        var s = _settings;
        Switch(L.T("settings.sidebar.show"), L.T("settings.sidebar.show_hint"),
            s.ShowSidebarPanel, v => s.ShowSidebarPanel = v);
        Switch(L.T("settings.sidebar.quick_buttons"), L.T("settings.sidebar.quick_buttons_hint"),
            s.ShowQuickButtons, v => s.ShowQuickButtons = v);
        Switch(L.T("settings.sidebar.show_apps"), L.T("settings.sidebar.show_apps_hint"),
            s.ShowSidebar, v => s.ShowSidebar = v);
        Slider(L.T("settings.sidebar.scale"), L.T("settings.sidebar.scale_hint"),
            50, 300, 1, s.SidebarScale * 100, v => s.SidebarScale = v / 100, v => $"{v:0}%");
        Slider(L.T("settings.sidebar.width"), L.T("settings.sidebar.width_hint"),
            44, 120, 1, s.SidebarWidth, v => s.SidebarWidth = v, v => $"{v:0}");
        Chips(L.T("settings.sidebar.icons"), L.T("settings.sidebar.icons_hint"),
            s.SidebarAlign, v => s.SidebarAlign = v,
            (SidebarAlign.Bottom, L.T("settings.sidebar.icons_bottom")), (SidebarAlign.Center, L.T("settings.sidebar.icons_center")), (SidebarAlign.Top, L.T("settings.sidebar.icons_top")));
    }

    private void BuildPopups()
    {
        var s = _settings;
        Switch(L.T("settings.popups.animation"), L.T("settings.popups.animation_hint"),
            s.PopupAnimation, v => s.PopupAnimation = v);
        Chips(L.T("settings.popups.slide_from"), L.T("settings.popups.slide_from_hint"),
            s.PopupSlide, v => s.PopupSlide = v,
            (PopupSlide.Auto, L.T("settings.popups.slide_auto")), (PopupSlide.FromLeft, L.T("common.side.left")), (PopupSlide.FromTop, L.T("common.side.top")),
            (PopupSlide.FromRight, L.T("common.side.right")), (PopupSlide.FromBottom, L.T("common.side.bottom")));

        Group(L.T("settings.popups.shadow_group"));
        Slider(L.T("settings.shadow.opacity"), L.T("settings.popups.shadow_opacity_hint"),
            0, 100, 5, s.PopupShadowOpacity * 100, v => s.PopupShadowOpacity = v / 100, v => v < 1 ? L.T("settings.shadow.none") : $"{v:0}%");
        Slider(L.T("settings.shadow.size"), L.T("settings.popups.shadow_size_hint"),
            0, 120, 2, s.PopupShadowSize, v => s.PopupShadowSize = v, v => v < 1 ? L.T("settings.shadow.none") : $"{v:0} px");

        Group(L.T("settings.popups.places_group"));
        var reset = Button(L.T("common.reset"), () => { });
        var label = DialogHost.LabelOf(reset);
        reset.Tapped += (_, _) =>
        {
            Host?.ResetPopups();
            label.Text = L.T("settings.popups.places_reset_done");
            reset.IsHitTestVisible = false;
            reset.Opacity = 0.5;
        };
        Row(L.T("settings.popups.places"),
            L.T("settings.popups.places_hint"), reset, L.T("common.reset"));
    }

    private void BuildEdgeBehavior()
    {
        var s = _settings;
        Chips(L.T("settings.edge.mode"), L.T("settings.edge.mode_hint"),
            s.EdgeMode, v => s.EdgeMode = v,
            (EdgeMode.Always, L.T("settings.edge.mode_always")), (EdgeMode.OnlyInTray, L.T("settings.edge.mode_in_tray")), (EdgeMode.Off, L.T("settings.edge.mode_off")));
        Chips(L.T("settings.edge.side"), L.T("settings.edge.side_hint"),
            s.EdgeSide, v => s.EdgeSide = v,
            (EdgeSide.Top, L.T("common.side.top")), (EdgeSide.Bottom, L.T("common.side.bottom")), (EdgeSide.Left, L.T("common.side.left")), (EdgeSide.Right, L.T("common.side.right")));
        Chips(L.T("settings.edge.monitors"), L.T("settings.edge.monitors_hint"),
            s.EdgeMonitors, v => s.EdgeMonitors = v,
            (EdgeMonitors.All, L.T("settings.edge.monitors_all")), (EdgeMonitors.PrimaryOnly, L.T("settings.edge.monitors_primary")), (EdgeMonitors.AllExceptPrimary, L.T("settings.edge.monitors_except_primary")));
        Slider(L.T("settings.edge.offset"), L.T("settings.edge.offset_hint"),
            -100, 100, 5, s.EdgeOffset * 100, v => s.EdgeOffset = v / 100,
            v => Math.Abs(v) < 0.5 ? L.T("settings.edge.offset_center") : v < 0 ? L.T("settings.edge.offset_to_start", ("percent", $"{-v:0}")) : L.T("settings.edge.offset_to_end", ("percent", $"{v:0}")));
        Slider(L.T("settings.edge.trigger_zone"), L.T("settings.edge.trigger_zone_hint"),
            0, 150, 2, s.TriggerDistance, v => s.TriggerDistance = (int)v, v => v < 1 ? L.T("settings.edge.trigger_zone_touch") : $"{v:0} px");
        Slider(L.T("settings.edge.delay"), L.T("settings.edge.delay_hint"),
            0, 600, 10, s.HoverDelayMs, v => s.HoverDelayMs = (int)v, v => v < 1 ? L.T("settings.edge.delay_none") : L.T("units.milliseconds", ("value", $"{v:0}")));
        Switch(L.T("settings.edge.tab"), L.T("settings.edge.tab_hint"),
            s.ShowHandle, v => s.ShowHandle = v);
    }

    private void BuildEdgeLook()
    {
        var s = _settings;
        ColorRow(L.T("settings.edge_look.color"), L.T("settings.edge_look.color_hint"), PanelColors, () => s.PanelColor, v => s.PanelColor = v);
        Slider(L.T("settings.edge_look.opacity"), L.T("settings.edge_look.opacity_hint"),
            20, 100, 5, s.PanelOpacity * 100, v => s.PanelOpacity = v / 100, v => $"{v:0}%");
        Slider(L.T("settings.edge_look.corners"), L.T("settings.edge_look.corners_hint"), 0, 40, 1, s.PanelRadius, v => s.PanelRadius = v, v => $"{v:0}");
        Slider(L.T("settings.edge_look.padding"), L.T("settings.edge_look.padding_hint"), 0, 30, 1, s.PanelPadding, v => s.PanelPadding = v, v => $"{v:0}");
        Slider(L.T("settings.edge_look.scale"), L.T("settings.edge_look.scale_hint"), 50, 250, 1, s.EdgeScale * 100, v => s.EdgeScale = v / 100, v => $"{v:0}%");
        Slider(L.T("settings.edge_look.speed"), L.T("settings.edge_look.speed_hint"),
            0, 1000, 20, s.AnimationMs, v => s.AnimationMs = v, v => v < 1 ? L.T("settings.no_animation") : L.T("units.milliseconds", ("value", $"{v:0}")));
        Switch(L.T("settings.edge_look.notch"), L.T("settings.edge_look.notch_hint"),
            s.PanelNotch, v => s.PanelNotch = v);
        Switch(L.T("settings.edge_look.glass"), L.T("settings.edge_look.glass_hint"), s.PanelGlass, v => s.PanelGlass = v);
        Slider(L.T("settings.edge_look.glow"), L.T("settings.edge_look.glow_hint"),
            0, 100, 5, s.GlowIntensity * 100, v => s.GlowIntensity = v / 100, v => v < 1 ? L.T("settings.edge_look.glow_none") : $"{v:0}%");

        Group(L.T("settings.edge_look.shadow_group"));
        Slider(L.T("settings.shadow.opacity"), L.T("settings.edge_look.shadow_opacity_hint"),
            0, 100, 5, s.PanelShadowOpacity * 100, v => s.PanelShadowOpacity = v / 100, v => v < 1 ? L.T("settings.shadow.none") : $"{v:0}%");
        Slider(L.T("settings.shadow.size"), L.T("settings.edge_look.shadow_size_hint"),
            0, 80, 2, s.PanelShadowSize, v => s.PanelShadowSize = v, v => v < 1 ? L.T("settings.shadow.none") : $"{v:0} px");
    }

    private void BuildIcons()
    {
        var s = _settings;
        Slider(L.T("settings.icons.size"), L.T("settings.icons.size_hint"),
            12, 40, 1, s.IconSize, v => s.IconSize = v, v => $"{v:0}");
        Slider(L.T("settings.icons.gap"), L.T("settings.icons.gap_hint"),
            0, 30, 1, s.TileGap, v => s.TileGap = v, v => $"{v:0}");
        Slider(L.T("settings.icons.open_button_gap"), L.T("settings.icons.open_button_gap_hint"),
            0, 40, 1, s.OpenButtonGap, v => s.OpenButtonGap = v, v => $"{v:0}");
        Slider(L.T("settings.icons.button_size"), L.T("settings.icons.button_size_hint"),
            8, 32, 1, s.OpenButtonSize, v => s.OpenButtonSize = v, v => $"{v:0}");
        Slider(L.T("settings.icons.badge_size"), L.T("settings.icons.badge_size_hint"),
            10, 26, 1, s.BadgeSize, v => s.BadgeSize = v, v => $"{v:0}");
        ColorRow(L.T("settings.icons.badge_color"), L.T("settings.icons.badge_color_hint"), BadgeColors, () => s.BadgeColor, v => s.BadgeColor = v);
        Chips(L.T("settings.icons.badge_corner"), L.T("settings.icons.badge_corner_hint"),
            s.BadgeCorner, v => s.BadgeCorner = v,
            (BadgeCorner.BottomRight, L.T("settings.icons.badge_bottom_right")), (BadgeCorner.BottomLeft, L.T("settings.icons.badge_bottom_left")),
            (BadgeCorner.TopRight, L.T("settings.icons.badge_top_right")), (BadgeCorner.TopLeft, L.T("settings.icons.badge_top_left")));
    }

    // ───────────────────────────── Notifications ─────────────────────────────

    private void BuildNotifications()
    {
        var s = _settings;
        var dnd = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 440 };
        var until = Host?.DndUntil;
        foreach (var (text, off, when) in MainWindow.DndOptions())
        {
            var on = off && until == null;
            var label = new TextBlock
            {
                Text = text, FontSize = 13, FontFamily = Look.UiFont,
                Foreground = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text),
                FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            };
            var face = new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(13, 6, 13, 7), Child = label,
                Background = Look.Brush(on ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20)), BorderBrush = Look.Brush(on ? Look.Accent : Look.Line2),
            };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 6, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(face);
            Motion.AttachPress(face);
            cell.Tapped += (_, _) => { Host?.SetDnd(when()); Rebuild(); };
            dnd.Children.Add(cell);
        }
        var status = until == null ? L.T("settings.notifications.dnd_off")
            : until == DateTime.MaxValue ? L.T("settings.notifications.dnd_until_turned_off")
            : L.T("settings.notifications.dnd_until", ("time", L.Date(until.Value.ToLocalTime(), "HH:mm")));
        Row(L.T("settings.notifications.dnd"), L.T("settings.notifications.dnd_hint", ("status", status)), dnd, L.T("settings.search_words.dnd"));

        Switch(L.T("settings.notifications.hide_while_sharing"), L.T("settings.notifications.hide_while_sharing_hint"),
            s.QuietWhileSharing, v => s.QuietWhileSharing = v);
        Slider(L.T("settings.notifications.volume"), L.T("settings.notifications.volume_hint"),
            0, 100, 1, s.NotifyVolume * 100, v => s.NotifyVolume = v / 100, v => v < 1 ? L.T("settings.notifications.volume_none") : $"{v:0}%");
        Slider(L.T("settings.notifications.duration"), L.T("settings.notifications.duration_hint"),
            1, 10, 1, s.NotifySeconds, v => s.NotifySeconds = v, v => L.T("units.seconds", ("value", $"{v:0}")));
        Row(L.T("settings.notifications.test"), L.T("settings.notifications.test_hint"),
            Line(Button(L.T("settings.notifications.test_button"), () => Host?.TestNotification()), Button(L.T("settings.notifications.sound_button"), () => Host?.PlayNotificationSound(_settings.NotifyVolume))),
            L.T("settings.search_words.test_notification"));
        var clear = Button(L.T("common.clear"), () => { });
        clear.Tapped += (_, _) =>
        {
            Host?.ClearNotifications();
            DialogHost.LabelOf(clear).Text = L.T("settings.notifications.cleared"); // feedback, as in the WPF version: shows it worked
            clear.IsHitTestVisible = false;
            clear.Opacity = 0.5;
        };
        Switch(L.T("settings.notifications.keep_history"), L.T("settings.notifications.keep_history_hint"),
            s.NotifyHistory, v => s.NotifyHistory = v);
        Row(L.T("settings.notifications.history"), L.T("settings.notifications.history_hint"), clear, L.T("common.clear"));

        Group(L.T("settings.notifications.sites_group"));
        if (_notifySites is not { Count: > 0 } sites) Note(L.T("settings.notifications.sites_none"));
        else
        {
            Note(L.T("settings.notifications.sites_note"));
            foreach (var (origin, allowed) in sites)
                Chips(UrlUtil.SiteName(origin), "", allowed, v => SetNotifySite(origin, v),
                    (true, L.T("settings.notifications.site_allowed")), (false, L.T("settings.notifications.site_blocked")));
        }
        LoadNotifySites();
    }

    /// <summary>Sites with a saved answer about notifications; the engine gives them later than the page is built.</summary>
    private List<(string Origin, bool Allowed)>? _notifySites;
    private bool _notifySitesLoading;

    /// <summary>Reads the list again and redraws the page only if it changed, otherwise every redraw would cause another.</summary>
    private async void LoadNotifySites()
    {
        if (_notifySitesLoading || Host == null) return;
        _notifySitesLoading = true;
        try
        {
            if (await Host.SiteDataViewAsync() is not { } view) return;
            var sites = await NotifyPermission.LoadAsync(view);
            if (_notifySites != null ? sites.SequenceEqual(_notifySites) : sites.Count == 0) return;
            _notifySites = sites;
            Rebuild();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _notifySitesLoading = false; }
    }

    private async void SetNotifySite(string origin, bool allowed)
    {
        try
        {
            if (Host != null) await Host.SetNotifySiteAsync(origin, allowed);
        }
        catch (Exception ex) { Journal.Log(ex); }
        LoadNotifySites(); // shows what the engine really saved
    }

    // ───────────────────────────── Bookmarks ─────────────────────────────

    private void BuildBookmarks()
    {
        var s = _settings;
        Chips(L.T("settings.bookmarks.bar"), L.T("settings.bookmarks.bar_hint"),
            s.BookmarksBar, v => s.BookmarksBar = v,
            (BookmarksBarMode.StartPage, L.T("settings.bookmarks.bar_start_page")), (BookmarksBarMode.Always, L.T("settings.bookmarks.bar_always")), (BookmarksBarMode.Never, L.T("common.never_show")));
        Switch(L.T("settings.bookmarks.suggest"), L.T("settings.bookmarks.suggest_hint"),
            s.SuggestBookmarks, v => s.SuggestBookmarks = v);
        Slider(L.T("settings.bookmarks.font_size"), L.T("settings.bookmarks.font_size_hint"),
            10, 20, 0.5, s.BookmarkTextSize, v => s.BookmarkTextSize = v, v => v.ToString("0.#"));
        Slider(L.T("settings.site_icons.size"), L.T("settings.bookmarks.site_icons_hint"),
            12, 28, 1, s.BookmarkIconPx, v => s.BookmarkIconPx = v, v => v.ToString("0"));
        Slider(L.T("settings.bookmarks.folder_width"), L.T("settings.bookmarks.folder_width_hint"),
            200, 800, 10, s.BookmarkFolderMaxWidth, v => s.BookmarkFolderMaxWidth = v, v => v.ToString("0"));

        Group(L.T("settings.bookmarks.import_group"));
        var sources = Host?.BookmarkSources() ?? [];
        if (sources.Count == 0)
            Row(L.T("settings.bookmarks.no_browsers"), L.T("settings.bookmarks.no_browsers_hint"), Spacer());
        foreach (var src in sources)
            ButtonRow(src.Title, L.T("settings.bookmarks.import_hint"), L.T("settings.bookmarks.import_button"), () => Host?.ImportBookmarks(src));

        if (sources.Count > 0)
        {
            Group(L.T("settings.bookmarks.auto_import_group"));
            Chips(L.T("settings.bookmarks.auto_import"), L.T("settings.bookmarks.auto_import_hint"),
                s.BookmarkSync, v => s.BookmarkSync = v,
                (BookmarkSyncInterval.Off, L.T("settings.bookmarks.auto_import_off")), (BookmarkSyncInterval.Hours6, L.T("settings.bookmarks.auto_import_6_hours")),
                (BookmarkSyncInterval.Hours12, L.T("settings.bookmarks.auto_import_12_hours")), (BookmarkSyncInterval.Day, L.T("settings.bookmarks.auto_import_day")),
                (BookmarkSyncInterval.Week, L.T("settings.bookmarks.auto_import_week")));
            if (!sources.Any(x => string.Equals(x.File, s.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase)))
                s.BookmarkSyncFile = sources[0].File; // the first found by default (usually Yandex)
            Chips(L.T("settings.bookmarks.auto_import_source"), s.BookmarkLastImportUtc is { } last
                    ? L.T("settings.bookmarks.last_import", ("date", L.Date(last.ToLocalTime(), "dd.MM.yyyy HH:mm")))
                    : L.T("settings.bookmarks.not_imported_yet"),
                Math.Max(0, sources.ToList().FindIndex(x => x.File == s.BookmarkSyncFile)),
                v => s.BookmarkSyncFile = sources[v].File,
                sources.Select((x, i) => (i, x.Title)).ToArray());
        }

        Group(L.T("settings.bookmarks.html_group"));
        ButtonRow(L.T("settings.bookmarks.html_import"), L.T("settings.bookmarks.html_import_hint"),
            L.T("common.choose_file_ellipsis"), () => Host?.ImportBookmarksHtml());
        ButtonRow(L.T("settings.bookmarks.html_export"), L.T("settings.bookmarks.html_export_hint"),
            L.T("common.save_ellipsis"), () => Host?.ExportBookmarks());
    }

    // ───────────────────────────── Tabs ─────────────────────────────

    private void BuildTabs()
    {
        var s = _settings;
        Chips(L.T("settings.tabs.after_close"), L.T("settings.tabs.after_close_hint"),
            s.TabCloseTarget, v => s.TabCloseTarget = v,
            (TabCloseTarget.Previous, L.T("settings.tabs.after_close_previous")), (TabCloseTarget.Rightmost, L.T("settings.tabs.after_close_rightmost")), (TabCloseTarget.NewTab, L.T("tabs.new_tab")));
        Switch(L.T("settings.tabs.reactions"), L.T("settings.tabs.reactions_hint"),
            s.TabReactions, v => s.TabReactions = v);

        Group(L.T("settings.tabs.look_group"));
        Slider(L.T("settings.site_icons.size"), L.T("settings.tabs.site_icons_hint"),
            12, 28, 1, s.BookmarkIconPx, v => s.BookmarkIconPx = v, v => v.ToString("0"));
        Slider(L.T("settings.tabs.font_size"), L.T("settings.tabs.font_size_hint"), 9, 18, 0.5, s.TabTextSize, v => s.TabTextSize = v, v => v.ToString("0.#"));
        ColorRow(L.T("settings.tabs.text_color"), L.T("settings.tabs.text_color_hint"),
            TabTextColors, () => s.TabTextColor, v => s.TabTextColor = v);
        ColorRow(L.T("settings.tabs.active_color"), L.T("settings.tabs.active_color_hint"),
            TabActiveColors, () => s.TabActiveColor, v => s.TabActiveColor = v);
        Slider(L.T("settings.tabs.width"), L.T("settings.tabs.width_hint"),
            100, 400, 10, s.TabWidth, v => s.TabWidth = v, v => v.ToString("0"));
        Slider(L.T("settings.tabs.height"), L.T("settings.tabs.height_hint"),
            26, 41, 1, s.TabHeight, v => s.TabHeight = v, v => v.ToString("0"));
        Slider(L.T("settings.tabs.corners"), L.T("settings.tabs.corners_hint"),
            0, 14, 1, s.TabRadius, v => s.TabRadius = v, v => v.ToString("0"));

        Group(L.T("settings.tabs.special_group"));
        Chips(L.T("settings.tabs.special"), L.T("settings.tabs.special_hint"),
            s.SpecialTabs ?? SpecialTabStyle.Outline, v => s.SpecialTabs = v,
            (SpecialTabStyle.Outline, L.T("settings.tabs.special_outline")), (SpecialTabStyle.Bar, L.T("settings.tabs.special_bar")));
        _tabSample = new SpecialTabSample(Host?.Profiles.FirstOrDefault(p => p != Host.CurrentProfile));
        _tabSample.Update(s);
        var sample = new StackPanel { Spacing = 10 };
        sample.Children.Add(RowHint(L.T("settings.tabs.special_sample_note")));
        sample.Children.Add(_tabSample);
        Add(RowFrame(sample), L.T("settings.search_words.special_tabs"));
    }

    private SpecialTabSample? _tabSample;

    // ───────────────────────────── Downloads ─────────────────────────────

    private void BuildDownloads()
    {
        var s = _settings;
        Chips(L.T("settings.downloads.button"), L.T("settings.downloads.button_hint"),
            s.DownloadButton, v => s.DownloadButton = v,
            (DownloadButtonMode.Always, L.T("settings.downloads.button_always")), (DownloadButtonMode.WhenActive, L.T("settings.downloads.button_when_active")), (DownloadButtonMode.Never, L.T("common.never_show")));

        // Button icon: the standard arrow or your own picture.
        FrameworkElement preview = new FontIcon { Glyph = "", FontFamily = Look.IconFont, FontSize = 18, Foreground = Look.Brush(Look.Text) };
        if (!string.IsNullOrEmpty(s.DownloadButtonIcon)) preview = IconImage(s.DownloadButtonIcon, 22);
        var tile = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Background = Look.Brush(Look.Bar), Child = preview,
        };
        var iconRow = Line(tile, Button(L.T("common.own_picture_ellipsis"), async () =>
        {
            if (await PickIconAsync() is not { } icon) return;
            s.DownloadButtonIcon = icon;
            Notify();
            Rebuild();
        }));
        if (s.DownloadButtonIcon != null)
            iconRow.Children.Add(Button(L.T("settings.downloads.default_icon"), () => { s.DownloadButtonIcon = null; Notify(); Rebuild(); }));
        Row(L.T("settings.button_icon"), L.T("settings.downloads.icon_hint"), iconRow, L.T("settings.search_words.downloads_icon"));

        var folderText = new TextBlock
        {
            Text = Downloads.Folder(), Foreground = Look.Brush(Look.Muted), FontSize = 12.5, MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        };
        ToolTipService.SetToolTip(folderText, folderText.Text);
        var folderRow = Line(folderText, Button(L.T("common.edit_ellipsis"), async () =>
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Host?.Hwnd ?? 0);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            s.DownloadFolder = folder.Path;
            Notify();
            Rebuild();
        }));
        if (!string.IsNullOrWhiteSpace(s.DownloadFolder))
            folderRow.Children.Add(Button(L.T("common.by_default"), () => { s.DownloadFolder = null; Notify(); Rebuild(); }));
        Row(L.T("settings.downloads.folder"), L.T("settings.downloads.folder_hint"), folderRow, L.T("settings.search_words.downloads_folder"));
        Switch(L.T("settings.downloads.ask"), L.T("settings.downloads.ask_hint"), s.DownloadAsk, v => s.DownloadAsk = v);

        Group(L.T("downloads.title"));
        Row(L.T("settings.downloads.list"), L.T("settings.downloads.list_hint"),
            Line(Button(L.T("common.open_folder"), () => Downloads.OpenFolder()), Button(L.T("downloads.clear_list"), () => Downloads.Clear())), L.T("settings.search_words.downloads_list"));
        if (_downloadsWatch == null)
        {
            _downloadsWatch = (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (Visibility == Visibility.Visible && !Searching && _pages[_page].Build == BuildDownloads) Rebuild();
            });
            Downloads.Items.CollectionChanged += _downloadsWatch;
            Unloaded += (_, _) => { if (_downloadsWatch != null) Downloads.Items.CollectionChanged -= _downloadsWatch; _downloadsWatch = null; };
        }
        if (Downloads.Items.Count == 0) Note(L.T("settings.downloads.empty"));
        foreach (var d in Downloads.Items.Take(50)) DownloadRow(d);
    }

    private System.Collections.Specialized.NotifyCollectionChangedEventHandler? _downloadsWatch;

    /// <summary>Download row in the settings (as in the WPF version): icon, name, state; a click on the name opens the file.</summary>
    private void DownloadRow(DownloadRecord d)
    {
        var icon = new Image { Source = FileIcons.For(d.Path), Width = 26, Height = 26 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        if (d.FileExists)
        {
            buttons.Children.Add(SmallIcon("", L.T("common.open"), () => Downloads.OpenFile(d)));
            buttons.Children.Add(SmallIcon("", L.T("downloads.show_in_folder"), () => Downloads.ShowInFolder(d)));
        }
        else if (!d.IsActive && d.Url.Length > 0)
            buttons.Children.Add(SmallIcon("", L.T("downloads.retry"), () => Downloads.Again(d)));
        if (d.IsActive) buttons.Children.Add(SmallIcon("", L.T("downloads.cancel_tip"), () => Downloads.Cancel(d)));
        else buttons.Children.Add(SmallIcon("", L.T("downloads.remove_from_list"), () => Downloads.Remove(d)));
        Add(ListRow(icon, d.FileName, d.StatusText, null, buttons, ""), d.FileName);
    }

    /// <summary>Picture from a data URL (button icon, search button).</summary>
    private static FrameworkElement IconImage(string? icon, double size)
    {
        var image = new Image { Width = size, Height = size, Stretch = Stretch.Uniform };
        if (icon != null && icon.IndexOf("base64,", StringComparison.Ordinal) is var i and >= 0)
            _ = SetImageAsync(image, icon[(i + 7)..]);
        return image;
    }

    private static async Task SetImageAsync(Image image, string base64)
    {
        try { image.Source = await TabIcons.DecodeAsync(Convert.FromBase64String(base64)); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Own picture for an icon: file pick, downscale to 96 pixels; null: cancelled or unreadable.</summary>
    private async Task<string?> PickIconAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Host?.Hwnd ?? 0);
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif" }) picker.FileTypeFilter.Add(ext);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return null;
            return await ImageFiles.ToDataUrlAsync(file.Path, 96);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Host != null) await Host.Dialogs.Info(L.T("images.not_opened_title"), L.T("bookmark_icon.bad_file"));
            return null;
        }
    }

    // ───────────────────────────── Extensions ─────────────────────────────

    private Action? _extChanged;

    private void BuildExtensions()
    {
        if (_extChanged == null)
        {
            _extChanged = () => { if (Visibility == Visibility.Visible && !Searching && _pages[_page].Build == BuildExtensions) Rebuild(); };
            ExtensionsHub.Changed += _extChanged;
            Unloaded += (_, _) => { if (_extChanged != null) ExtensionsHub.Changed -= _extChanged; _extChanged = null; };
        }

        Group(L.T("settings.extensions.manager_group"));
        Row(L.T("settings.button_icon"), L.T("settings.extensions.icon_hint"), ManagerIconPicker(), L.T("settings.search_words.extensions_icon"));
        Slider(L.T("settings.extensions.icon_size"), L.T("settings.extensions.icon_size_hint"),
            12, 28, 1, _settings.AddressBarIconSize, v => _settings.AddressBarIconSize = v, v => v.ToString("0"));
        Slider(L.T("settings.extensions.icon_gap"), L.T("settings.extensions.icon_gap_hint"),
            0, 16, 1, _settings.AddressBarIconSpacing, v => _settings.AddressBarIconSpacing = v, v => v.ToString("0"));
        Chips(L.T("settings.extensions.popup_mode"), L.T("settings.extensions.popup_mode_hint"),
            _settings.ExtPopupMode, v => _settings.ExtPopupMode = v,
            (ExtPopupMode.Professional, L.T("settings.extensions.popup_professional")), (ExtPopupMode.Compact, L.T("settings.extensions.popup_compact")));
        GroupsEditor();

        Group(L.T("settings.extensions.install_group"));
        ButtonRow("Chrome Web Store", L.T("settings.extensions.web_store_hint"), L.T("settings.extensions.open_store_button"),
            () => ExtensionsHub.OpenUrl("https://chromewebstore.google.com/"));
        ButtonRow(L.T("settings.extensions.load_unpacked"), L.T("settings.extensions.load_unpacked_hint"),
            L.T("settings.extensions.choose_folder_button"), () => _ = ExtensionsHub.LoadUnpackedAsync());
        ImportRow();
        Switch(L.T("settings.extensions.auto_update"), L.T("settings.extensions.auto_update_hint"),
            _settings.ExtAutoUpdate, v => _settings.ExtAutoUpdate = v);
        var checkLabel = new TextBlock();
        var check = Button(L.T("settings.extensions.check_now_button"), () => { });
        check.Tapped += async (_, _) =>
        {
            var text = DialogHost.LabelOf(check);
            check.IsHitTestVisible = false;
            text.Text = L.T("settings.extensions.checking");
            var updated = await ExtensionsHub.CheckUpdatesAsync();
            text.Text = updated.Count == 0 ? L.T("settings.extensions.all_updated") : L.T("settings.extensions.updated_count", ("count", updated.Count));
            check.IsHitTestVisible = true;
        };
        Row(L.T("extensions.check_updates"), L.T("settings.extensions.check_updates_hint"), check, L.T("settings.extensions.check_now_button"));

        Group(L.T("settings.extensions.list_group"));
        ButtonRow(L.T("settings.extensions.save_list"), L.T("settings.extensions.save_list_hint"), L.T("common.save"), () => _ = ExtensionsHub.ExportListAsync());
        ButtonRow(L.T("settings.extensions.install_list"), L.T("settings.extensions.install_list_hint"), L.T("common.choose_file_ellipsis"), () => _ = ExtensionsHub.ImportListAsync());

        var visible = ExtensionsHub.Visible;
        Group(L.T("settings.extensions.installed_group", ("count", visible.Count)));
        if (ExtensionsHub.Runtime == null)
        {
            Note(L.T("settings.extensions.loading"));
            return;
        }
        if (ExtensionsHub.Paused)
            ButtonRow(L.T("settings.extensions.paused"), L.T("settings.extensions.paused_hint"), L.T("settings.extensions.unpause_button"),
                () => _ = ExtensionsHub.SetPausedAsync(false));
        foreach (var section in ExtensionsHub.Open.Sections())
        {
            if (section.Title != null) Note(section.Title);
            foreach (var e in section.Items) ExtensionRow(e);
        }
        Note(L.T("settings.extensions.per_profile_note"));
        Note(L.T("settings.extensions.incognito_note", ("about", ExtensionsHub.IncognitoAbout)));
    }

    // ───────────── a folder dragged onto the settings is an unpacked extension (as in the WPF version) ─────────────

    private Border? _dropOverlay;

    private void InitExtensionDrop()
    {
        AllowDrop = true;
        _dropOverlay = new Border
        {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            Background = Look.Brush(Color.FromArgb(0xD8, 0x10, 0x10, 0x10)), BorderBrush = Look.Brush(Look.Accent),
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14), Margin = new Thickness(12),
        };
        var text = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new FontIcon { Glyph = "\uEA86", FontFamily = Look.IconFont, FontSize = 44, Foreground = Look.Brush(Look.Accent), Margin = new Thickness(0, 0, 0, 14) });
        text.Children.Add(new TextBlock
        {
            Text = L.T("settings.extensions.drop_title"), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Look.Brush(Look.Text), HorizontalAlignment = HorizontalAlignment.Center, FontFamily = Look.UiFont,
        });
        text.Children.Add(new TextBlock
        {
            Text = L.T("settings.extensions.drop_text"), FontSize = 13, Foreground = Look.Brush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), FontFamily = Look.UiFont,
        });
        _dropOverlay.Child = text;
        SetColumnSpan(_dropOverlay, 2);
        Children.Add(_dropOverlay);

        DragOver += (_, e) =>
        {
            var ok = e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);
            e.AcceptedOperation = ok ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            if (ok) e.DragUIOverride.Caption = L.T("extensions.add");
            _dropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        };
        DragLeave += (_, _) => _dropOverlay.Visibility = Visibility.Collapsed;
        Drop += async (_, e) =>
        {
            _dropOverlay.Visibility = Visibility.Collapsed;
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var deferral = e.GetDeferral();
            List<string> folders;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                folders = items.OfType<Windows.Storage.StorageFolder>().Select(f => f.Path).Where(ExtensionsHub.LooksLikeExtension).ToList();
            }
            catch (Exception ex) { Journal.Log(ex); return; }
            finally { deferral.Complete(); }
            if (folders.Count == 0)
            {
                if (Host != null) await Host.Dialogs.Info(L.T("settings.extensions.not_extension_title"), L.T("settings.extensions.not_extension_text"));
                return;
            }
            ShowExtensionsPage();
            await ExtensionsHub.LoadUnpackedFoldersAsync(folders);
        };
    }

    private void ExtensionRow(ExtensionEntry e)
    {
        FrameworkElement icon = ExtensionsHub.Icon(e, 32) is { } img
            ? new Image { Source = img, Width = 26, Height = 26 }
            : new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(6), Background = Look.Brush(Look.CardHover) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var on = ExtensionsHub.IsOn(e.Id);
        var toggle = new Border { Width = 42, Height = 24, CornerRadius = new CornerRadius(12), Background = Look.Brush(on ? Look.Accent : Look.CardHover) };
        var knob = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Fill = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Color.FromArgb(255, 0x9B, 0x9B, 0xA8)),
        };
        Motion.SetTranslation(knob, new System.Numerics.Vector3(on ? 22 : 4, 0, 0));
        var holder = new HandGrid { Width = 42, Height = 24, Background = Look.Brush(Colors.Transparent), Margin = new Thickness(0, 0, 4, 0) };
        holder.Children.Add(toggle);
        holder.Children.Add(knob);
        holder.Tapped += async (_, _) => await ExtensionsHub.SetEnabledAsync(e.Id, !ExtensionsHub.IsOn(e.Id));
        buttons.Children.Add(holder);
        var pinned = ExtensionsHub.Open.IsPinned(e.Id);
        buttons.Children.Add(SmallIcon(pinned ? "" : "", pinned ? L.T("settings.extensions.unpin_tip") : L.T("settings.extensions.pin_tip"),
            () => _ = ExtensionsHub.Open.TogglePinWithMessageAsync(e.Id)));
        buttons.Children.Add(SmallIcon("", L.T("extensions.about_menu"), async () =>
        {
            if (Host == null) return;
            var action = await Host.Dialogs.ExtensionInfo(e);
            if (action == "store") ExtensionsHub.OpenUrl(ExtensionLibrary.StoreUrl(e.Id));
            else if (action == "options") ExtensionsHub.OpenOptions(e.Id);
        }));
        // As in the extension manager: "Options" and "Download CRX/ZIP" (the WPF version showed the same list).
        buttons.Children.Add(SmallIcon("\uE713", L.T("extensions.options_tip"), () => ExtensionsHub.OpenOptions(e.Id), ExtensionsHub.IsEnabled(e.Id) && ExtensionsHub.HasOptions(e)));
        Grid? download = null;
        download = SmallIcon("\uE896", L.T("extensions.download_tip"), () => Look.Menu(new List<Look.MenuItem>
        {
            new(L.T("extensions.download_crx"), false, () => _ = ExtensionsHub.DownloadPackageAsync(e, true)),
            new(L.T("extensions.download_zip"), false, () => _ = ExtensionsHub.DownloadPackageAsync(e, false)),
        }).ShowAt(download, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }));
        buttons.Children.Add(download);
        buttons.Children.Add(SmallIcon("", L.T("common.delete"), () => _ = ExtensionsHub.AskRemoveAsync(e)));
        Add(ListRow(icon, ExtensionsHub.DisplayName(e), L.T("settings.extensions.version_and_type", ("version", e.Version), ("type", ExtensionsHub.TypeText(e))), null, buttons, ""),
            ExtensionsHub.DisplayName(e));
        var incognito = IncognitoCheck.Create(e, about: false);
        incognito.Margin = new Thickness(18, -2, 18, 12);
        Add(incognito, L.T("extensions.incognito.allow"));
    }

    private FrameworkElement ManagerIconPicker()
    {
        var panel = new WrapPanel { MaxWidth = 430, HorizontalAlignment = HorizontalAlignment.Right };
        var variants = ExtensionsHub.ManagerIconVariants.ToList();
        if (!string.IsNullOrEmpty(_settings.ExtButtonCustomIcon)) variants.Add("custom");
        foreach (var v in variants)
        {
            var selected = string.Equals(v, _settings.ExtButtonIcon, StringComparison.OrdinalIgnoreCase);
            var img = new Image { Source = ExtensionsHub.ManagerIcon(v, _settings.ExtButtonCustomIcon), Width = 22, Height = 22 };
            var tile = new HandGrid
            {
                Width = 36, Height = 36, Margin = new Thickness(3), Background = Look.Brush(Colors.Transparent),
            };
            tile.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8), Background = Look.Brush(selected ? Look.ActiveCard : Look.Bar),
                BorderBrush = Look.Brush(selected ? Look.Accent : Colors.Transparent), BorderThickness = new Thickness(1.5), Child = img,
            });
            var value = v;
            tile.Tapped += (_, _) =>
            {
                _settings.ExtButtonIcon = value;
                Notify();
                Rebuild();
            };
            panel.Children.Add(tile);
        }
        var pick = Button(L.T("common.own_picture_ellipsis"), async () =>
        {
            if (await PickIconAsync() is not { } icon) return;
            _settings.ExtButtonCustomIcon = icon;
            _settings.ExtButtonIcon = "custom";
            Notify();
            Rebuild();
        });
        pick.Margin = new Thickness(3);
        panel.Children.Add(pick);
        return panel;
    }

    /// <summary>Groups: names with one of the keywords go into their own section (in group order), the rest at the end.</summary>
    private void GroupsEditor()
    {
        _settings.ExtGroups ??= new();
        var list = new StackPanel { Width = 430, Spacing = 6 };
        for (var i = 0; i < _settings.ExtGroups.Count; i++)
        {
            var index = i;
            var g = _settings.ExtGroups[i];
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var box = Box(g.Keywords);
            void Commit()
            {
                if (box.Text.Trim() == g.Keywords) return;
                g.Keywords = box.Text.Trim();
                GroupsChanged(rebuild: false);
            }
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
            ToolTipService.SetToolTip(box, L.T("settings.extensions.group_keywords_tip"));
            row.Children.Add(box);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(SmallIcon("", L.T("common.move_up"), () => MoveGroup(index, -1), index > 0));
            buttons.Children.Add(SmallIcon("", L.T("common.move_down"), () => MoveGroup(index, 1), index < _settings.ExtGroups.Count - 1));
            buttons.Children.Add(SmallIcon("", L.T("settings.extensions.delete_group"), () => { _settings.ExtGroups.RemoveAt(index); GroupsChanged(); }));
            SetColumn(buttons, 1);
            row.Children.Add(buttons);
            list.Children.Add(row);
        }
        var add = Button(L.T("settings.extensions.add_group"), () => { _settings.ExtGroups.Add(new ExtGroup()); GroupsChanged(); });
        add.HorizontalAlignment = HorizontalAlignment.Left;
        list.Children.Add(add);
        Row(L.T("settings.extensions.groups"), L.T("settings.extensions.groups_hint"), list);
    }

    private void MoveGroup(int index, int delta)
    {
        var to = index + delta;
        if (to < 0 || to >= _settings.ExtGroups.Count) return;
        (_settings.ExtGroups[index], _settings.ExtGroups[to]) = (_settings.ExtGroups[to], _settings.ExtGroups[index]);
        GroupsChanged();
    }

    private void GroupsChanged(bool rebuild = true)
    {
        // Extension lists are rebuilt once the groups are applied (ApplyUi → ExtensionsHub.RaiseChanged), not a step earlier.
        Notify();
        if (rebuild) Rebuild();
    }

    private void ImportRow()
    {
        Grid? b = null;
        b = (Grid)Button(L.T("settings.extensions.choose_browser_button"), () =>
        {
            var sources = ExtensionImport.FindSources();
            var items = new List<Look.MenuItem>();
            if (sources.Count == 0) items.Add(new(L.T("settings.extensions.no_browsers"), false, () => { }) { Enabled = false });
            foreach (var src in sources)
            {
                var captured = src;
                items.Add(new(captured.Title, false, () => { if (Host != null) _ = Host.Dialogs.ImportExtensions(captured); }));
            }
            Look.Menu(items).ShowAt(b, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        Row(L.T("settings.extensions.import"), L.T("settings.extensions.import_hint"), b, L.T("settings.search_words.extensions_import"));
    }

    // ───────────────────────────── Search ─────────────────────────────

    private void BuildSearch()
    {
        var s = _settings;
        Chips(L.T("settings.search.engine"), L.T("settings.search.engine_hint"),
            s.SearchEngine, v => s.SearchEngine = v,
            (SearchEngine.Google, "Google"), (SearchEngine.Yandex, L.T("services.yandex")));

        Group(L.T("settings.search.suggest_group"));
        Slider(L.T("settings.search.suggest_animation"), L.T("settings.search.suggest_animation_hint"),
            0, 600, 20, s.SuggestAnimationMs, v => s.SuggestAnimationMs = v, v => v < 1 ? L.T("settings.no_animation") : L.T("units.milliseconds", ("value", $"{v:0}")));
        Switch(L.T("settings.search.suggest_fade"), L.T("settings.search.suggest_fade_hint"),
            s.SuggestAnimationFade, v => s.SuggestAnimationFade = v);

        Group(L.T("settings.search.buttons_group"));
        Note(L.T("settings.search.buttons_note"));
        var list = s.SearchButtons ??= SearchButton.Defaults();
        void Commit() { Notify(); Rebuild(); }
        for (var i = 0; i < list.Count; i++) SearchButtonRow(list, i, Commit);

        Row(L.T("settings.search.own_button"), L.T("settings.search.own_button_hint"),
            Line(Button(L.T("settings.search.add_button"), async () =>
            {
                if (Host == null) return;
                var result = await Host.Dialogs.SearchButtonEdit(new SearchButton(), isNew: true, PickIconAsync);
                if (result == null) return;
                list.Add(result);
                Commit();
            }), Button(L.T("settings.search.restore_button"), () => { s.SearchButtons = SearchButton.Defaults(); Commit(); })), L.T("settings.search_words.search_buttons"));
    }

    private void SearchButtonRow(List<SearchButton> list, int index, Action commit)
    {
        var b = list[index];
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var on = new Border { Width = 42, Height = 24, CornerRadius = new CornerRadius(12), Background = Look.Brush(b.On ? Look.Accent : Look.CardHover) };
        var knob = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Fill = Look.Brush(b.On ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Color.FromArgb(255, 0x9B, 0x9B, 0xA8)),
        };
        Motion.SetTranslation(knob, new System.Numerics.Vector3(b.On ? 22 : 4, 0, 0));
        var holder = new HandGrid { Width = 42, Height = 24, Background = Look.Brush(Colors.Transparent), Margin = new Thickness(0, 0, 10, 0) };
        holder.Children.Add(on);
        holder.Children.Add(knob);
        holder.Tapped += (_, _) => { b.On = !b.On; commit(); };
        buttons.Children.Add(holder);
        buttons.Children.Add(SmallIcon("", L.T("common.move_left"), () => { (list[index - 1], list[index]) = (list[index], list[index - 1]); commit(); }, index > 0));
        buttons.Children.Add(SmallIcon("", L.T("common.move_right"), () => { (list[index + 1], list[index]) = (list[index], list[index + 1]); commit(); }, index < list.Count - 1));
        buttons.Children.Add(SmallIcon("", L.T("common.edit"), async () =>
        {
            if (Host == null) return;
            var result = await Host.Dialogs.SearchButtonEdit(b, isNew: false, PickIconAsync);
            if (result == null) return;
            list[index] = result;
            commit();
        }));
        buttons.Children.Add(SmallIcon("", L.T("common.delete"), () => { list.RemoveAt(index); commit(); }, !b.Builtin));
        var icon = new Border { Width = 26, Height = 26, Child = MainWindow.SearchButtonIcon(b, 22) };
        Add(ListRow(icon, b.Hint.Length > 0 ? b.Hint : b.Name,
                b.Builtin ? L.T("settings.search.builtin_button_hint") : b.Url, null, buttons, ""),
            b.Name + " " + b.Hint + " " + b.Url);
    }

    // ───────────────────────────── Keyboard shortcuts ─────────────────────────────

    private void BuildShortcuts()
    {
        foreach (var group in BrowserShortcut.All.GroupBy(x => x.Group))
        {
            Group(group.Key);
            foreach (var sc in group) Row(sc.Title, sc.Hint, KeyChips(sc.Keys), sc.Keys);
        }
        Group(L.T("settings.section.profiles"));
        Row(L.T("settings.profiles.to_main"), L.T("settings.keys.own_shortcut_hint"), KeyChips(_settings.ProfileHotkey), _settings.ProfileHotkey);
    }

    /// <summary>Shortcuts as "keys": "Ctrl+W  ·  Ctrl+F4" is two labels.</summary>
    private static FrameworkElement KeyChips(string keys)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 360 };
        foreach (var k in keys.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            panel.Children.Add(new Border
            {
                Background = Look.Brush(Look.CardHover), BorderBrush = Look.Brush(Look.Line2), BorderThickness = new Thickness(1, 1, 1, 2),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(6, 3, 0, 3),
                Child = new TextBlock { Text = k, FontSize = 12.5, Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont },
            });
        return panel;
    }
}

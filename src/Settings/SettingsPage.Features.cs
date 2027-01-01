using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>
/// The "Browser features" section: what the program can do but does not show in the interface (launch commands, gestures, hidden menus).
/// Nothing is configured here, only the engine flags page opens from the first row. A new feature that is hard to notice: a line here and its texts in Locales.
/// </summary>
public sealed partial class SettingsPage
{
    /// <summary>The command itself says it all: these have no "_how" text.</summary>
    private static readonly HashSet<string> NoHow = ["launch.per_monitor", "launch.new_window", "launch.addresses", "launch.exit"];

    // l10n-keys: settings.features.*
    private void BuildFeatures()
    {
        FeatureGroup("flags");
        FlagsRow();

        FeatureGroup("launch");
        Note(L.T("settings.features.launch.note"));
        Feature("launch.layout", "--window 1 https://youtube.com --window 2 https://github.com", "--window primary --window 2 https://github.com https://youtube.com");
        Feature("launch.monitor", "--monitor 2", "--monitor 2 https://github.com");
        Feature("launch.on_monitor", "--on-monitor 2 https://github.com https://youtube.com");
        Feature("launch.per_monitor", "--window-per-monitor");
        Feature("launch.new_window", "--new-window", "--new-window --monitor 2");
        Feature("launch.addresses", "https://github.com https://youtube.com", "\"C:\\Pages\\page.html\"");
        Feature("launch.exit", "--exit");
        Feature("launch.transfer", "--export \"D:\\MyBrowser.zip\"", "--import \"D:\\MyBrowser.zip\"");

        FeatureGroup("page", "full_screen", "full_screen_panel", "screenshot", "qr", "media", "translate", "ask_lens", "find_image", "find_text", "spelling", "open_link", "drag_image", "zoom");

        FeatureGroup("video", "pop_out", "menu");
        FeatureKeys("video.play", L.T("settings.features.video.key_space"));
        FeatureKeys("video.seek", "←  ·  →");
        FeatureKeys("video.volume", "↑  ·  ↓");
        FeatureKeys("video.mute", "M");
        FeatureKeys("video.full_screen", L.T("settings.features.video.key_full_screen"));

        FeatureGroup("tabs", "auto_reload", "menu", "tear_off", "middle_click", "mute_site", "preview", "devices");
        FeatureGroup("windows", "caption_menu", "profile_window", "taskbar");
        FeatureGroup("address", "file", "layout", "settings");
        FeatureGroup("bookmarks", "middle_click", "drag", "icon");
        FeatureGroup("apps", "drop_file", "reorder", "move_edge", "menu", "auto_reload");
        FeatureGroup("tablo", "drag", "tile_menu", "menu", "paste");
        FeatureGroup("extensions", "pause", "download", "incognito");
    }

    /// <summary>The engine flags page. Its own "Restart" button does nothing in WebView2, so ours is here.</summary>
    private void FlagsRow()
    {
        var restart = L.T("settings.features.flags.restart_button");
        Row(L.T("settings.features.flags.page"), L.T("settings.features.flags.page_text"),
            Line(Button("browser://flags", () => ExtensionsHub.OpenUrl(UrlUtil.FlagsUrl), primary: true), Button(restart, async () =>
            {
                if (Host == null) return;
                if (await Host.Dialogs.Ask(L.T("settings.general.language_restart_title"), L.T("settings.features.flags.restart_text"), 440,
                        L.T("settings.general.language_restart_button"), L.T("settings.general.language_later_button")) == 0) Program.Restart();
            })), "browser://flags chrome://flags edge://flags " + restart);
    }

    private void FeatureGroup(string id, params string[] features)
    {
        Group(L.T("settings.features." + id + ".group"));
        foreach (var f in features) Feature($"{id}.{f}");
    }

    private void FeatureKeys(string id, string keys) => Row(L.T("settings.features." + id), "", KeyChips(keys), keys);

    /// <summary>What it is (gray), how to use it (light), and launch commands with a copy button.</summary>
    private void Feature(string id, params string[] commands)
    {
        var key = "settings.features." + id;
        var (title, text) = (L.T(key), L.T(key + "_text"));
        var how = NoHow.Contains(id) ? "" : L.T(key + "_how");
        var body = new StackPanel();
        body.Children.Add(RowTitle(title));
        body.Children.Add(RowHint(text));
        if (how.Length > 0)
        {
            var line = RowHint(how);
            line.Foreground = Look.Brush(Look.Text);
            line.Margin = new Thickness(0, 5, 0, 0);
            body.Children.Add(line);
        }
        for (var i = 0; i < commands.Length; i++)
        {
            var row = CommandRow(commands[i]);
            row.Margin = new Thickness(0, i == 0 ? 10 : 6, 0, 0);
            body.Children.Add(row);
        }
        Add(RowFrame(body), $"{title} {text} {how} {string.Join(" ", commands)}");
    }

    /// <summary>The short form is shown, the copied one has the full path to the program: it works in a shortcut and in the Run window.</summary>
    private static Border CommandRow(string arguments)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = "MyBrowser.exe " + arguments, FontSize = 12.5, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap,
            Foreground = Look.Brush(Look.Text), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4),
        });
        var copy = CopyButton($"\"{Environment.ProcessPath}\" {arguments}");
        SetColumn(copy, 1);
        grid.Children.Add(copy);
        return new Border
        {
            Background = Look.Brush(Look.ContentBg), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 3, 5, 3), Child = grid,
        };
    }

    /// <summary>An icon button that copies the text; a check mark for a moment means it is copied.</summary>
    private static Grid CopyButton(string text)
    {
        var icon = new FontIcon { Glyph = "\uE8C8", FontFamily = Look.IconFont, FontSize = 13, Foreground = Look.Brush(Look.Muted) };
        var version = 0;
        var copy = Look.Button(icon, 30, 26, "", async () =>
        {
            if (!await CopyTextAsync(text)) return;
            var mine = ++version;
            icon.Glyph = "\uE73E";
            await Task.Delay(1500);
            if (mine == version) icon.Glyph = "\uE8C8";
        });
        copy.VerticalAlignment = VerticalAlignment.Center;
        Hint.AttachAtCursor(copy, L.T("common.copy"));
        return copy;
    }

    /// <summary>The clipboard may be held by another program: a few attempts.</summary>
    private static async Task<bool> CopyTextAsync(string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                return true;
            }
            catch (Exception ex)
            {
                if (attempt >= 2) { Journal.Log(ex); return false; }
            }
            await Task.Delay(30);
        }
    }
}

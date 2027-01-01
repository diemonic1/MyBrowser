using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// "Download audio and video" in the page menu: a submenu with a row per file or radio. A press starts a download or copies the link of the radio,
/// and the menu stays open so that the next one can be chosen.
/// </summary>
/// <param name="window">The window of the page: "Save as" opens from it.</param>
internal sealed class PageMediaMenu(CoreWebView2 cw, TabContext context, nint window, Action<string> copy)
{
    private const double Width = 380, Pad = 7;

    private readonly MediaDownloads _downloads = new(cw, context);

    /// <summary>A menu item closes the menu on any press, a separator does nothing: the rows live in separators with an empty template (docs/ARCHITECTURE.md, item 87).</summary>
    private static readonly Lazy<ControlTemplate> Empty = new(() => (ControlTemplate)XamlReader.Load(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='MenuFlyoutSeparator'><Border/></ControlTemplate>"));

    public MenuFlyoutSubItem Create(List<MediaItem> items, double itemHeight)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = items.All(x => x.IsLive) ? L.T("page_menu.media_radio") : L.T("page_menu.media"),
            Icon = new FontIcon { Glyph = "\uE896", FontFamily = Look.IconFont },
        };
        var height = itemHeight * 2;
        var wide = items.Any(x => x.IsVideo); // one column for the pictures, so that the names stand in line
        foreach (var item in items)
        {
            var row = new Row(this, item, height, wide);
            var place = new MenuFlyoutSeparator { Template = Empty.Value, Width = Width, Height = height, Padding = new Thickness(0), Margin = new Thickness(0) };
            place.Loaded += (_, _) =>
            {
                if (VisualTreeHelper.GetChildrenCount(place) > 0 && VisualTreeHelper.GetChild(place, 0) is Border { Child: null } host) host.Child = row.View;
                row.Load();
            };
            sub.Items.Add(place);
        }
        return sub;
    }

    private sealed class Row
    {
        private readonly PageMediaMenu _menu;
        private readonly TextBlock _title, _about;
        private readonly FontIcon _sign, _stub;
        private readonly Border _cover;
        private MediaItem _item;
        private DownloadRecord? _record;
        private bool _loaded, _busy;
        private int _flash;

        public Grid View { get; }

        public Row(PageMediaMenu menu, MediaItem item, double height, bool wide)
        {
            (_menu, _item) = (menu, item);
            var side = height - 2 * Pad - 4; // 4: the gaps between the rows
            var column = wide ? Math.Round(side * 16 / 9) : side;
            _stub = Sign("", 18, Look.PopupMuted);
            _cover = new Border
            {
                Width = item.IsVideo ? column : side, Height = side, CornerRadius = new CornerRadius(5), Background = Look.Brush(Glass.Veil(Look.ActiveCard)),
                Child = _stub, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            _title = new TextBlock { FontSize = 13.5, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
            _about = new TextBlock { FontSize = 12, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.PopupMuted), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 2, 0, 0) };
            _sign = Sign("", 14, Look.PopupMuted);
            var names = new StackPanel { Margin = new Thickness(12, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(_title);
            names.Children.Add(_about);

            var content = new Grid { Padding = new Thickness(Pad, Pad, 14, Pad) };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(names, 1);
            Grid.SetColumn(_sign, 2);
            content.Children.Add(_cover);
            content.Children.Add(names);
            content.Children.Add(_sign);

            var hover = new Border { CornerRadius = new CornerRadius(6), Background = Look.Brush(Look.RowHover) };
            View = new Grid { Background = Look.Brush(Colors.Transparent), Margin = new Thickness(4, 2, 4, 2) };
            View.Children.Add(hover);
            View.Children.Add(content);
            Motion.AttachHover(View, hover);
            Motion.AttachPress(content);
            View.Tapped += async (_, e) =>
            {
                e.Handled = true;
                await PressAsync();
            };
            Show();
        }

        private static FontIcon Sign(string glyph, double size, Windows.UI.Color color) => new()
        {
            Glyph = glyph, FontFamily = Look.IconFont, FontSize = size, Foreground = Look.Brush(color), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        private void Show(string? about = null, string? sign = null)
        {
            _title.Text = _item.Title;
            _stub.Glyph = _item.IsLive ? "\uEC05" : _item.IsVideo ? "\uE714" : "\uE8D6";
            _about.Text = about ?? (_item.IsLive ? L.T("page_menu.media_live") : About());
            _sign.Glyph = sign ?? (_item.IsLive ? "\uE8C8" : "\uE896");
            _sign.Foreground = Look.Brush(sign == null ? Look.PopupMuted : Look.Accent);
        }

        private string About()
        {
            var known = new[] { MediaNames.Duration(_item.Duration), _item.Size > 0 ? DownloadRecord.Size(_item.Size) : "" }.Where(x => x.Length > 0).ToList();
            return known.Count > 0 ? string.Join(" · ", known) : UrlUtil.HostOf(_item.Url);
        }

        /// <summary>The submenu is open for the first time: the picture and the size, if it is not known yet.</summary>
        public async void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var cover = CoverAsync();
                if (!_item.IsLive && _item.Size == 0)
                {
                    var told = await _menu._downloads.LookAsync(_item);
                    if (_record == null && !_busy) { _item = told; Show(); }
                }
                await cover;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        private async Task CoverAsync()
        {
            var data = _item.Cover is { } url ? await _menu._downloads.PictureAsync(url, _item.Referer) : null;
            if (data == null && _item.Place is { } place) data = await _menu.FrameAsync(place);
            if (data is not { Length: > 0 }) return;
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(data.AsBuffer());
                stream.Seek(0);
                var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelHeight = (int)_cover.Height * 2 };
                await image.SetSourceAsync(stream);
                _cover.Child = null;
                _cover.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException) { /* not a picture (SVG, for example): the sign remains */ }
        }

        private async Task PressAsync()
        {
            if (_busy || _record is { IsActive: true }) return; // a second press does not start the same thing again
            if (_item.IsLive) { Copy(); return; }
            _busy = true;
            try
            {
                Show(L.T("page_menu.media_starting"));
                var (record, item) = await _menu._downloads.StartAsync(_item, _menu.Window);
                _item = item;
                if (record != null) Follow(record);
                else if (item.IsLive) Copy();
                else Show();
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                Show(L.T("page_menu.media_failed"), "\uE783");
            }
            finally { _busy = false; }
        }

        private async void Copy()
        {
            _menu.Copy(_item.Url);
            Show(L.T("page_menu.media_copied"), "\uE73E");
            var flash = ++_flash;
            await Task.Delay(2000);
            if (flash == _flash) Show();
        }

        /// <summary>The row shows how the download goes while the menu is open.</summary>
        private void Follow(DownloadRecord record)
        {
            if (_record != null) _record.PropertyChanged -= OnRecord;
            _record = record;
            record.PropertyChanged += OnRecord;
            OnRecord(record, new PropertyChangedEventArgs(nameof(DownloadRecord.StatusText)));
        }

        private void OnRecord(object? sender, PropertyChangedEventArgs e)
        {
            if (_record is not { } record || e.PropertyName != nameof(DownloadRecord.StatusText)) return;
            switch (record.State)
            {
                case DownloadState.Completed: Show(L.T("page_menu.media_done"), "\uE73E"); break;
                case DownloadState.Cancelled: Show(); break;
                case DownloadState.Failed: Show(record.StatusText, "\uE783"); break;
                default: Show(record.StatusText); break;
            }
            if (!record.IsActive) record.PropertyChanged -= OnRecord;
        }
    }

    private nint Window => window;
    private void Copy(string url) => copy(url);

    /// <summary>A frame of a video from another site: scripts are not given it, so it is cut out of a page shot.</summary>
    private async Task<byte[]?> FrameAsync(PageArea place)
    {
        try { return (await AreaShot.TakeAsync((method, json) => cw.CallDevToolsProtocolMethodAsync(method, json).AsTask(), place)).Png; }
        catch { return null; } // the page is closed or hidden
    }
}

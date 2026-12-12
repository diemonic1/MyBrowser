using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyBrowser;

public sealed class CatalogCard : Notify
{
    public required CatalogEntry Entry { get; init; }
    public byte[]? Png { get; set; }

    public Brush Brush
    {
        get
        {
            try
            {
                var b = (SolidColorBrush)new BrushConverter().ConvertFromString(Entry.Color)!;
                b.Freeze();
                return b;
            }
            catch { return BrandBrush.For(Entry.Name); }
        }
    }

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        set { if (Set(ref _icon, value)) Raise(nameof(HasIcon)); }
    }

    public bool HasIcon => _icon != null;
}

public partial class AddSiteWindow : Window
{
    public string? ResultUrl { get; private set; }
    public string? ResultName { get; private set; }
    public string? ResultIconUrl { get; private set; }
    public byte[]? ResultIconPng { get; private set; }

    private readonly List<CatalogCard> _cards = Catalog.All.Select(e => new CatalogCard { Entry = e }).ToList();

    public AddSiteWindow()
    {
        InitializeComponent();
        Dwm.Dark(this);
        CatalogList.ItemsSource = _cards;
        Loaded += (_, _) =>
        {
            UrlBox.Focus();
            _ = LoadLogosAsync();
        };
    }

    /// <summary>Логотипы подгружаются в фоне: сначала из кэша на диске, затем у самих сайтов.</summary>
    private async Task LoadLogosAsync()
    {
        using var gate = new SemaphoreSlim(6);
        await Task.WhenAll(_cards.Select(async card =>
        {
            await gate.WaitAsync();
            try
            {
                var path = Store.CatalogIconPath(card.Entry.Name);
                // Диск читаем и пишем вне потока интерфейса: окно открывается без подвисания.
                var png = await Task.Run(() =>
                    File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(30)
                        ? File.ReadAllBytes(path)
                        : null);

                if (png == null)
                {
                    var r = await IconService.FetchBestAsync(card.Entry.Url, null, card.Entry.IconUrl);
                    if (r != null)
                    {
                        png = r.Png;
                        var bytes = png;
                        _ = Task.Run(() => { try { File.WriteAllBytes(path, bytes); } catch { /* кэш необязателен */ } });
                    }
                }

                if (png != null)
                {
                    var image = await Task.Run(() => IconService.Decode(png)); // замороженная — годится для интерфейса
                    card.Png = png;
                    card.Icon = image;
                }
            }
            catch { /* нет иконки — останутся инициалы */ }
            finally { gate.Release(); }
        }));
    }

    private void UrlBox_TextChanged(object sender, TextChangedEventArgs e) =>
        ErrorText.Visibility = Visibility.Collapsed;

    private void AddCustom_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlUtil.TryNormalizeSite(UrlBox.Text);
        if (url == null)
        {
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        var catalog = Catalog.FindByUrl(url);
        ResultUrl = url;
        ResultName = catalog?.Name ?? UrlUtil.HostOf(url);
        ResultIconUrl = catalog?.IconUrl;
        DialogResult = true;
    }

    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CatalogCard card) return;
        ResultUrl = card.Entry.Url;
        ResultName = card.Entry.Name;
        ResultIconUrl = card.Entry.IconUrl;
        ResultIconPng = card.Png;
        DialogResult = true;
    }
}

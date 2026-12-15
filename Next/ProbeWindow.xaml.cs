using System.IO;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace MyBrowser.Next;

public sealed partial class ProbeWindow : Window
{
    private const string StartPage = "https://ya.ru";

    private readonly nint _hwnd;
    private NotchWindow? _notch;
    private CompositionRoundedRectangleGeometry? _clipShape;
    private bool _cardShown;

    public ProbeWindow()
    {
        InitializeComponent();
        Title = "MyBrowser Next";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        _hwnd = WindowNative.GetWindowHandle(this);
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); }
        catch (Exception ex) { NextStore.Log(ex); }

        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(1280 * scale), area.Width), h = Math.Min((int)(820 * scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));

        foreach (var b in new UIElement[] { BackButton, ForwardButton, ReloadButton, NotchButton, CardButton, FloatButton })
            Motion.AttachPress(b);

        PageFrame.SizeChanged += (_, _) => UpdatePageClip();
        Closed += (_, _) => App.ExitApp();
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            if (!NextStore.IsSeeded) Status.Text = "Один раз копирую настройки и входы в аккаунты из MyBrowser…";
            await NextStore.EnsureSeededAsync();
            Status.Text = "";
            var env = await CoreWebView2Environment.CreateWithOptionsAsync("", NextStore.WebViewDir,
                new CoreWebView2EnvironmentOptions());
            await Page.EnsureCoreWebView2Async(env);
            Page.CoreWebView2.SourceChanged += (_, _) => Address.Text = Page.Source?.ToString() ?? "";
            Page.CoreWebView2.DocumentTitleChanged += (_, _) => Title = Page.CoreWebView2.DocumentTitle + " — MyBrowser Next";
            Page.CoreWebView2.Navigate(StartPage);
            _notch = new NotchWindow();
        }
        catch (Exception ex)
        {
            NextStore.Log(ex);
            Status.Text = "Не удалось запустить страницу: " + ex.Message;
        }
    }

    /// <summary>Скруглённые углы страницы — обрезкой композиции, без своих окон и масок.</summary>
    private void UpdatePageClip()
    {
        var visual = Motion.VisualOf(PageFrame);
        if (_clipShape == null)
        {
            _clipShape = visual.Compositor.CreateRoundedRectangleGeometry();
            _clipShape.CornerRadius = new Vector2(10, 10);
            visual.Clip = visual.Compositor.CreateGeometricClip(_clipShape);
        }
        _clipShape.Size = new Vector2((float)PageFrame.ActualWidth, (float)PageFrame.ActualHeight);
    }

    public void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        Native.SetForegroundWindow(_hwnd);
    }

    /// <summary>Перед выходом: страница закрывается штатно, движок дописывает данные.</summary>
    public void Shutdown()
    {
        _notch?.Close();
        Page.Close();
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (Page.CanGoBack) Page.GoBack();
    }

    private void OnForward(object sender, RoutedEventArgs e)
    {
        if (Page.CanGoForward) Page.GoForward();
    }

    private void OnReload(object sender, RoutedEventArgs e) => Page.Reload();

    private void OnAddressKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || Page.CoreWebView2 == null) return;
        e.Handled = true;
        var text = Address.Text.Trim();
        if (text.Length == 0) return;
        string url;
        if (Uri.TryCreate(text, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https") url = abs.ToString();
        else if (!text.Contains(' ') && text.Contains('.')) url = "https://" + text;
        else url = "https://ya.ru/search/?text=" + Uri.EscapeDataString(text);
        Page.CoreWebView2.Navigate(url);
        Page.Focus(FocusState.Programmatic);
    }

    private void OnToggleNotch(object sender, RoutedEventArgs e) => _notch?.Toggle();

    private void OnToggleCard(object sender, RoutedEventArgs e)
    {
        _cardShown = !_cardShown;
        if (_cardShown)
        {
            Card.Visibility = Visibility.Visible;
            Motion.SetOpacity(Card, 0f);
            Motion.SetScale(Card, 0.95f);
            Motion.Fade(Card, 1f, Motion.Show);
            Motion.Scale(Card, 1f, Motion.Show);
        }
        else
        {
            Motion.Scale(Card, 0.97f, Motion.Hide);
            Motion.Fade(Card, 0f, Motion.Hide, () =>
            {
                if (!_cardShown) Card.Visibility = Visibility.Collapsed;
            });
        }
    }
}

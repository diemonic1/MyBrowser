using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

public sealed partial class DialogHost
{
    /// <summary>
    /// "A new version is out": what has changed, "Install" and "Later". <paramref name="install"/> gets the progress (0–1) and returns an error for the user
    /// or null. true: the new version is waiting for the program to close.
    /// </summary>
    public Task<bool> Update(AppRelease release, Version current, Func<Action<double>, CancellationToken, Task<string?>> install)
    {
        TextBlock Text(string text, Color color) => new()
        {
            Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(color), FontFamily = Look.UiFont,
        };
        var stack = new StackPanel();
        stack.Children.Add(Heading(L.T("updates.available_title", ("version", release.Version))));
        stack.Children.Add(Text(release.PublishedUtc is { } published
            ? L.T("updates.available_text", ("current", current), ("date", L.Date(published.ToLocalTime(), "d MMMM yyyy")))
            : L.T("updates.available_text_no_date", ("current", current)), Look.PopupMuted));
        if (release.Notes.Length > 0)
        {
            var notes = Text(string.Join("\n", release.Notes.ReplaceLineEndings("\n").Split('\n').Select(line => line.StartsWith("- ") ? "•  " + line[2..] : line)), Look.Text);
            notes.IsTextSelectionEnabled = true;
            stack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 0x15, 0x15, 0x15)), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 12, 0, 0),
                Child = new ScrollViewer { Content = notes, MaxHeight = 260, Padding = new Thickness(12, 10, 12, 10), VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            });
        }
        var status = Text(L.T("updates.restart_note"), Look.PopupMuted);
        status.Margin = new Thickness(0, 12, 0, 16);
        stack.Children.Add(status);

        CancellationTokenSource? running = null;
        StackPanel Row(params FrameworkElement[] buttons)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            foreach (var b in buttons) row.Children.Add(b);
            stack.Children.Add(row);
            return row;
        }
        var page = ButtonOf(L.T("updates.open_page_button"), false, () => Network.OpenExternally(release.PageUrl));
        page.Visibility = Visibility.Collapsed; // only when it could not be installed from here
        StackPanel choice = null!, cancelling = null!;
        choice = Row(ButtonOf(L.T("updates.install_button"), true, Install), page, ButtonOf(L.T("updates.later_button"), false, () => Finish(false, stack)));
        cancelling = Row(ButtonOf(L.T("common.cancel"), false, () => running?.Cancel()));
        cancelling.Visibility = Visibility.Collapsed;

        async void Install()
        {
            if (running != null) return;
            using var cancel = running = new CancellationTokenSource();
            choice.Visibility = Visibility.Collapsed;
            cancelling.Visibility = Visibility.Visible;
            status.Foreground = new SolidColorBrush(Look.Text);
            var last = -1;
            void Show(double part)
            {
                var percent = (int)(part * 100);
                if (Interlocked.Exchange(ref last, percent) == percent) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (running != cancel) return;
                    status.Text = percent < 100 ? L.T("updates.downloading", ("percent", percent)) : L.T("updates.unpacking");
                });
            }
            Show(0);
            string? error = null;
            var cancelled = false;
            try { error = await install(Show, cancel.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception ex)
            {
                Journal.Log(ex);
                error = L.T("updates.error.other", ("error", ex.Message));
            }
            running = null;
            if (error == null && !cancelled) { Finish(true, stack); return; }
            status.Text = error ?? L.T("updates.restart_note");
            status.Foreground = new SolidColorBrush(error == null ? Look.PopupMuted : Color.FromArgb(255, 0xFF, 0x7A, 0x6B));
            page.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
            cancelling.Visibility = Visibility.Collapsed;
            choice.Visibility = Visibility.Visible;
        }

        _nextWidth = 500;
        return Run(stack, _ => { }, () =>
        {
            running?.Cancel();
            return (object)false;
        }).ContinueWith(t => (bool)t.Result);
    }
}

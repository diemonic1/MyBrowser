using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Dialogs needed by settings.
public sealed partial class DialogHost
{
    /// <summary>
    /// "Search button" dialog (like SearchButtonDialog of the WPF version): name, tooltip, search address and icon.
    /// Returns the changed copy, or null if closed without "Save".
    /// </summary>
    public Task<SearchButton?> SearchButtonEdit(SearchButton button, bool isNew, Func<Task<string?>> pickIcon)
    {
        var b = button.Copy();
        var stack = new StackPanel();
        stack.Children.Add(Heading(isNew ? L.T("search.button_editor.new_title") : L.T("search.button_editor.title")));
        var name = Field(stack, L.T("common.name"), b.Name);
        var hint = Field(stack, L.T("search.button_editor.hint"), b.Hint);
        TextBox? url = null;
        var preview = new Border { Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0) };
        void Redraw()
        {
            if (url != null) b.Url = url.Text.Trim();
            preview.Child = MainWindow.SearchButtonIcon(b, 24);
        }
        if (!b.Builtin)
        {
            url = Field(stack, L.T("search.button_editor.url"), b.Url);
            url.LostFocus += (_, _) => Redraw();
            stack.Children.Add(Label(L.T("search.button_editor.icon")));
            var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
            icons.Children.Add(preview);
            icons.Children.Add(ButtonOf(L.T("common.own_picture_ellipsis"), false, async () =>
            {
                if (await pickIcon() is not { } icon) return;
                b.Icon = icon;
                Redraw();
            }));
            icons.Children.Add(ButtonOf(L.T("search.button_editor.no_picture"), false, () => { b.Icon = null; Redraw(); }));
            stack.Children.Add(icons);
            Redraw();
        }

        void Save()
        {
            if (url != null)
            {
                var fixedUrl = UrlUtil.TryNormalizeSite(url.Text.Trim().Replace("{q}", "QQQ"))?.Replace("QQQ", "{q}");
                if (fixedUrl == null) { url.Focus(FocusState.Programmatic); MarkInvalid(url, true); return; }
                b.Url = fixedUrl;
            }
            b.Name = name.Text.Trim();
            if (b.Name.Length == 0) b.Name = b.Builtin ? L.T("search.builtin_name") : UrlUtil.HostOf(b.Url);
            b.Hint = hint.Text.Trim();
            if (b.Hint.Length == 0) b.Hint = b.Name;
            Finish(b);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ButtonOf(L.T("common.save"), true, Save));
        buttons.Children.Add(ButtonOf(L.T("common.cancel"), false, () => Finish(null)));
        stack.Children.Add(buttons);
        foreach (var box in new[] { name, hint, url }.OfType<TextBox>())
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter) return;
                e.Handled = true;
                Save();
            };
        return Run(stack, _ => { }, () => (object?)null, name, select: true).ContinueWith(t => t.Result as SearchButton, TaskScheduler.FromCurrentSynchronizationContext());
    }
}

using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Окна, нужные настройкам.
public sealed partial class DialogHost
{
    /// <summary>
    /// Окно «Кнопка поиска» (как SearchButtonDialog WPF-версии): название, подсказка, адрес поиска и иконка.
    /// Возвращает изменённую копию или null, если закрыли без «Сохранить».
    /// </summary>
    public Task<SearchButton?> SearchButtonEdit(SearchButton button, bool isNew, Func<Task<string?>> pickIcon)
    {
        var b = button.Copy();
        var stack = new StackPanel();
        stack.Children.Add(Heading(isNew ? "Новая кнопка поиска" : "Кнопка поиска"));
        var name = Field(stack, "Название", b.Name);
        var hint = Field(stack, "Подсказка при наведении", b.Hint);
        TextBox? url = null;
        var preview = new Border { Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0) };
        void Redraw()
        {
            if (url != null) b.Url = url.Text.Trim();
            preview.Child = MainWindow.SearchButtonIcon(b, 24);
        }
        if (!b.Builtin)
        {
            url = Field(stack, "Адрес поиска — {q} заменится запросом, например https://site.com/search?q={q}", b.Url);
            url.LostFocus += (_, _) => Redraw();
            stack.Children.Add(Label("Иконка"));
            var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
            icons.Children.Add(preview);
            icons.Children.Add(ButtonOf("Своя картинка…", false, async () =>
            {
                if (await pickIcon() is not { } icon) return;
                b.Icon = icon;
                Redraw();
            }));
            icons.Children.Add(ButtonOf("Без картинки", false, () => { b.Icon = null; Redraw(); }));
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
            if (b.Name.Length == 0) b.Name = b.Builtin ? "Поиск" : UrlUtil.HostOf(b.Url);
            b.Hint = hint.Text.Trim();
            if (b.Hint.Length == 0) b.Hint = b.Name;
            Finish(b);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ButtonOf("Сохранить", true, Save));
        buttons.Children.Add(ButtonOf("Отмена", false, () => Finish(null)));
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

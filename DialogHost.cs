using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Что ввели в окне закладки.</summary>
/// <param name="Icon">Выбранная иконка — закрепить за адресом; null — не меняли (или выбрали «Авто»).</param>
/// <param name="IconAuto">Выбрали «Авто»: иконка снова берётся со страниц сайта.</param>
public sealed record BookmarkInput(bool Saved, bool Delete, string Title, string? Url, byte[]? Icon = null, bool IconAuto = false);

/// <summary>
/// Свои окна-вопросы (никаких MessageBox): затемнение поверх окна браузера и карточка в оформлении программы —
/// #1E1E1E, рамка #333333, скругление 12 (как BookmarkDialog и Dialogs WPF-версии). Показывается по одному.
/// </summary>
public sealed partial class DialogHost : Grid
{
    private readonly Border _card;
    private readonly Grid _cardHost;
    private double _nextWidth = 460;
    private TaskCompletionSource<object?>? _open;
    private Action? _cancel;
    private FrameworkElement? _focusBack;

    public bool IsOpen => Visibility == Visibility.Visible;

    public DialogHost()
    {
        Visibility = Visibility.Collapsed;
        Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0));
        var shadow = new Border { IsHitTestVisible = false };
        PanelShadow.Attach(shadow, 12, Look.MenuBg);
        _card = new Border
        {
            Background = new SolidColorBrush(Look.MenuBg), BorderBrush = new SolidColorBrush(Look.MenuBorder), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(20, 16, 20, 16), Width = 460,
        };
        _cardHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _cardHost.Children.Add(shadow);
        _cardHost.Children.Add(_card);
        Children.Add(_cardHost);
        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || _cancel == null) return;
            e.Handled = true;
            _cancel();
        };
        // Нажатия мимо карточки ничего не должны доставать из-под окна.
        // Щелчок на затемнённый фон позади карточки — то же, что «Отмена» / Esc.
        PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (_cancel == null || e.OriginalSource is not DependencyObject source) return;
            for (var x = source; x != null; x = VisualTreeHelper.GetParent(x))
                if (x == _card) return;
            _cancel();
        };
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text, FontSize = 12, Margin = new Thickness(0, 0, 0, 4), Foreground = new SolidColorBrush(Look.Muted), FontFamily = Look.UiFont,
    };

    private static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14),
        Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont, TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>Надпись кнопки <see cref="ButtonOf"/> (чтобы поменять текст): ищется внутри кнопки, а не по её устройству.</summary>
    public static TextBlock LabelOf(FrameworkElement button)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(button);
        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case TextBlock t: return t;
                case Panel p: foreach (var c in p.Children) stack.Push(c); break;
                case Border { Child: { } c }: stack.Push(c); break;
            }
        }
        throw new InvalidOperationException("У кнопки нет надписи");
    }

    /// <summary>Кнопка окна (DialogButton / PrimaryButton WPF-версии): карточка #202020, главная — цвета акцента.</summary>
    internal static FrameworkElement ButtonOf(string text, bool primary, Action click)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = 13, FontFamily = Look.UiFont, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(primary ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text),
            FontWeight = primary ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Margin = new Thickness(18, 0, 18, 0),
        };
        var hover = new Border
        {
            CornerRadius = new CornerRadius(9), IsHitTestVisible = false,
            Background = new SolidColorBrush(primary ? Color.FromArgb(0x30, 0, 0, 0) : Look.CardHover),
        };
        // Подсветка лежит под текстом: иначе непрозрачный CardHover прячет надпись при наведении.
        var inner = new Grid();
        inner.Children.Add(hover);
        inner.Children.Add(label);
        var face = new Border { CornerRadius = new CornerRadius(9), Background = new SolidColorBrush(primary ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20)), Child = inner };
        var b = new HandGrid { Height = 34, MinWidth = 90 };
        b.Children.Add(face);
        Motion.AttachHover(b, hover);
        Motion.AttachPress(face);
        b.Tapped += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    private Task<T> Run<T>(UIElement content, Action<TaskCompletionSource<object?>> start, Func<T> onCancel, UIElement? focus = null, bool select = false)
    {
        if (_open != null) Finish(null);
        var tcs = new TaskCompletionSource<object?>();
        _open = tcs;
        _focusBack = FocusManager.GetFocusedElement(XamlRoot) as FrameworkElement;
        _card.Child = content;
        _card.Width = _nextWidth;
        _nextWidth = 460;
        _cancel = () => Finish(onCancel());
        start(tcs);
        Visibility = Visibility.Visible;
        Motion.SetOpacity(this, 0);
        Motion.Fade(this, 1, Motion.Show);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (focus is Control c) c.Focus(FocusState.Programmatic);
            if (select && focus is TextBox t) t.SelectAll();
        });
        return tcs.Task.ContinueWith(t => (T)t.Result!, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Finish(object? result)
    {
        var tcs = _open;
        _open = null;
        _cancel = null;
        Motion.Fade(this, 0, Motion.Hide, () => { if (_open == null) { Visibility = Visibility.Collapsed; _card.Child = null; } });
        try { _focusBack?.Focus(FocusState.Programmatic); } catch { /* элемента уже нет */ }
        tcs?.TrySetResult(result);
    }

    /// <summary>Сообщение с одной кнопкой «Понятно».</summary>
    public Task Info(string heading, string text) => ChooseCore(true, heading, text, "Понятно");

    /// <summary>Вопрос с кнопками; возвращает номер нажатой (-1 — закрыли без выбора). Первая кнопка — главная.</summary>
    public Task<int> Choose(string heading, string text, params string[] buttons) => ChooseCore(false, heading, text, buttons);

    private Task<int> ChooseCore(bool info, string heading, string text, params string[] buttons)
    {
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(Heading(heading));
        stack.Children.Add(new TextBlock
        {
            Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
            Margin = new Thickness(0, 0, 0, 18),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var texts = info ? buttons : [.. buttons, "Отмена"];
        TaskCompletionSource<object?>? tcs = null;
        for (var i = 0; i < texts.Length; i++)
        {
            var index = i;
            var cancelButton = !info && i == texts.Length - 1;
            row.Children.Add(ButtonOf(texts[i], i == 0, () => Finish(cancelButton ? -1 : index)));
        }
        stack.Children.Add(row);
        return Run(stack, t => tcs = t, () => (object)-1).ContinueWith(t => (int)(t.Result ?? -1));
    }

    /// <summary>
    /// Окно «Закладка» / «Папка»: название и адрес. Удалить — кнопкой слева (если можно).
    /// <paramref name="icons"/> — выбор иконки (у закладки на сайт, в окне «Изменить»).
    /// </summary>
    public Task<BookmarkInput> Bookmark(string heading, string title, string? url, bool isFolder, bool canDelete, IconPicker? icons = null)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        var titleBox = Field(stack, "Название", title);
        TextBox? urlBox = isFolder ? null : Field(stack, "Адрес", url ?? "");
        byte[]? icon = null;
        var iconAuto = false;
        if (icons != null && !isFolder) BuildIconPicker(stack, icons, (png, auto) => (icon, iconAuto) = (png, auto));
        var buttons = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(right, 1);
        buttons.Children.Add(right);

        void Save()
        {
            if (isFolder && titleBox.Text.Trim().Length == 0) { titleBox.Focus(FocusState.Programmatic); return; }
            if (urlBox != null && UrlUtil.NormalizeAddress(urlBox.Text.Trim()) is not { Length: > 0 }) { urlBox.Focus(FocusState.Programmatic); return; }
            Finish(new BookmarkInput(true, false, titleBox.Text.Trim(), urlBox?.Text.Trim(), icon, iconAuto));
        }
        if (canDelete) buttons.Children.Add(ButtonOf("Удалить", false, () => Finish(new BookmarkInput(false, true, "", null))));
        right.Children.Add(ButtonOf("Сохранить", true, Save));
        right.Children.Add(ButtonOf("Отмена", false, () => Finish(new BookmarkInput(false, false, "", null))));
        stack.Children.Add(buttons);
        foreach (var box in new[] { titleBox, urlBox }.OfType<TextBox>())
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter) return;
                e.Handled = true;
                Save();
            };
        return Run(stack, _ => { }, () => (object)new BookmarkInput(false, false, "", null), titleBox, select: true)
            .ContinueWith(t => (BookmarkInput)t.Result!);
    }

    /// <summary>Своё содержимое с кнопкой «Закрыть» (импорт и экспорт закладок).</summary>
    public Task Custom(string heading, FrameworkElement body, string closeText = "Закрыть")
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        stack.Children.Add(body);
        var close = ButtonOf(closeText, false, () => Finish(null));
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 14, 0, 0);
        stack.Children.Add(close);
        return Run(stack, _ => { }, () => (object?)null).ContinueWith(_ => { });
    }

    /// <summary>Закрыть, что бы ни было открыто (например, закрывается профиль).</summary>
    public void Dismiss() => _cancel?.Invoke();

    private static TextBox Field(Panel parent, string label, string value)
    {
        parent.Children.Add(Label(label));
        var box = new TextBox
        {
            Text = value, FontSize = 13, Padding = new Thickness(8, 6, 8, 6), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            SelectionHighlightColor = Look.Brush(Look.SelectionColor),
            SelectionHighlightColorWhenNotFocused = Look.Brush(Look.SelectionColor),
        };
        var fill = new SolidColorBrush(Color.FromArgb(255, 0x12, 0x12, 0x12));
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = fill;
            box.Resources["TextControlBorderBrush" + state] = new SolidColorBrush(state == "Focused" ? Look.Muted : Look.Line2);
            box.Resources["TextControlForeground" + state] = new SolidColorBrush(Look.Text);
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1);
        box.CornerRadius = new CornerRadius(6);
        var holder = new Border { Margin = new Thickness(0, 0, 0, 12), Child = box };
        parent.Children.Add(holder);
        return box;
    }
}

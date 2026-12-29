using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>What was entered in the bookmark dialog.</summary>
/// <param name="Icon">The chosen icon to pin to the address; null means not changed (or "Auto" was chosen).</param>
/// <param name="IconAuto">"Auto" was chosen: the icon is taken from the site's pages again.</param>
public sealed record BookmarkInput(bool Saved, bool Delete, string Title, string? Url, byte[]? Icon = null, bool IconAuto = false);

/// <summary>
/// Our own question dialogs (no MessageBox): a dimming over the browser window and a card in the program's style:
/// #1E1E1E, border #333333, corner radius 12 (like BookmarkDialog and Dialogs of the WPF version). Shown one at a time.
/// </summary>
public sealed partial class DialogHost : Grid
{
    private readonly Border _card;
    private readonly Grid _cardHost;
    private double _nextWidth = 460;
    private bool _nextOfPage;
    private Action? _cancel;

    private readonly Border _shadow;

    public bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>The card changed size (a standalone question window adjusts to it).</summary>
    public event Action<Windows.Foundation.Size>? CardResized;

    /// <summary>
    /// The card is the whole window (<see cref="DialogWindow"/>): no dimming, shadow, border or rounding (the window itself gives them).
    /// A click outside does not close such a window.
    /// </summary>
    public bool Plain
    {
        get => _plain;
        set
        {
            _plain = value;
            _shadow.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            _card.BorderThickness = new Thickness(value ? 0 : 1);
            _card.CornerRadius = new CornerRadius(value ? 0 : 12);
        }
    }
    private bool _plain;

    public DialogHost()
    {
        Visibility = Visibility.Collapsed;
        Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0));
        var shadow = new Border { IsHitTestVisible = false };
        _shadow = shadow;
        var shade = PanelShadow.Attach(shadow, 12, Look.MenuBg);
        _card = new Border
        {
            Background = new SolidColorBrush(Look.MenuBg), BorderBrush = new SolidColorBrush(Look.MenuBorder), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(20, 16, 20, 16), Width = 460,
        };
        Glass.Attach(shadow, _card, 12, Look.MenuBg, shade);
        _cardHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _cardHost.Children.Add(shadow);
        _cardHost.Children.Add(_card);
        Children.Add(_cardHost);
        _card.SizeChanged += (_, e) => CardResized?.Invoke(e.NewSize);
        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || _cancel == null) return;
            e.Handled = true;
            _cancel();
        };
        // Clicks past the card must not reach anything under the dialog.
        // A click on the dimmed backdrop behind a message is the same as "OK"; questions, input and password do not close this way (typed text is not lost).
        PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (_cancel == null || _plain || Top is not { DismissOnClick: true } || e.OriginalSource is not DependencyObject source) return;
            for (var x = source; x != null; x = VisualTreeHelper.GetParent(x))
                if (x == _card) return;
            _cancel();
        };
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text, FontSize = 12, Margin = new Thickness(0, 0, 0, 4), Foreground = new SolidColorBrush(Look.PopupMuted), FontFamily = Look.UiFont,
    };

    private static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14),
        Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont, TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>The caption of a <see cref="ButtonOf"/> button (to change the text): searched inside the button, not by its structure.</summary>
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
        throw new InvalidOperationException("The button has no caption");
    }

    /// <summary>Dialog button (DialogButton / PrimaryButton of the WPF version): card #202020, the primary one in accent color.</summary>
    internal static FrameworkElement ButtonOf(string text, bool primary, Action click, FrameworkElement? icon = null)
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
        // The highlight lies under the text: otherwise the opaque CardHover hides the caption on hover.
        var inner = new Grid();
        inner.Children.Add(hover);
        if (icon == null) inner.Children.Add(label);
        else
        {
            label.Margin = new Thickness(0);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(14, 0, 18, 0) };
            line.Children.Add(icon);
            line.Children.Add(label);
            inner.Children.Add(line);
        }
        var face = new Border { CornerRadius = new CornerRadius(9), Background = new SolidColorBrush(primary ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20)), Child = inner };
        var b = new HandGrid { Height = 34, MinWidth = 90 };
        b.Children.Add(face);
        Motion.AttachHover(b, hover);
        Motion.AttachPress(face);
        b.Tapped += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    /// <summary>An open question dialog. Dialogs are stacked: a new one goes on top, when closed the previous one is visible again, with what was typed in it.</summary>
    private sealed class Frame
    {
        public required TaskCompletionSource<object?> Tcs;
        public required UIElement Content;
        public required Func<object?> OnCancel;
        public FrameworkElement? FocusBack;
        public UIElement? Focus;
        public double Width;
        public bool DismissOnClick;
        public bool OfPage;
        /// <summary>Whether it can be closed by Esc / "Cancel" now (the password dialog cannot while the check is running).</summary>
        public Func<bool>? CanCancel;
    }

    private readonly List<Frame> _frames = new();
    private Frame? Top => _frames.Count > 0 ? _frames[^1] : null;

    /// <summary>
    /// Shows a dialog over the open ones (before, a new one silently closed the open one: a page alert erased a typed password, a displaced
    /// sync question turned into a refusal). <paramref name="dismissOnClick"/>: a click on the dimming closes it (messages only;
    /// questions, input and password need a button or Esc, as in the WPF version).
    /// </summary>
    private Task<T> Run<T>(UIElement content, Action<TaskCompletionSource<object?>> start, Func<T> onCancel, UIElement? focus = null, bool select = false,
        bool dismissOnClick = false, Func<bool>? canCancel = null)
    {
        var frame = new Frame
        {
            Tcs = new TaskCompletionSource<object?>(), Content = content, OnCancel = () => onCancel(), Focus = focus, Width = _nextWidth,
            DismissOnClick = dismissOnClick, OfPage = _nextOfPage, CanCancel = canCancel, FocusBack = FocusManager.GetFocusedElement(XamlRoot) as FrameworkElement,
        };
        _nextWidth = 460;
        _nextOfPage = false;
        var wasOpen = _frames.Count > 0;
        _frames.Add(frame);
        start(frame.Tcs);
        Show(frame, fade: !wasOpen);
        if (select && focus is TextBox t) DispatcherQueue.TryEnqueue(() => t.SelectAll());
        return frame.Tcs.Task.ContinueWith(t => (T)t.Result!, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Show(Frame frame, bool fade)
    {
        _card.Child = frame.Content;
        _card.Width = frame.Width;
        // In a narrow app popup the card is no wider than it.
        var room = Parent is FrameworkElement { ActualWidth: > 0 } parent ? parent.ActualWidth : 0;
        _cardHost.MaxWidth = room > 0 && !_plain ? Math.Max(240, room - 24) : double.PositiveInfinity;
        _card.MaxWidth = _cardHost.MaxWidth;
        _cancel = () => { if (frame.CanCancel?.Invoke() != false) Finish(frame.OnCancel(), frame.Content); };
        Visibility = Visibility.Visible;
        if (fade)
        {
            Motion.SetOpacity(this, 0);
            Motion.Fade(this, 1, Motion.Show);
        }
        DispatcherQueue.TryEnqueue(() => { if (Top == frame && frame.Focus is Control c) c.Focus(FocusState.Programmatic); });
    }

    /// <summary>
    /// Closes a dialog with answer <paramref name="result"/>: the top one, or the one whose content is <paramref name="content"/> (the password
    /// dialog closes after a background check, and a page alert may have appeared on top of it meanwhile).
    /// </summary>
    private void Finish(object? result, UIElement? content = null)
    {
        var frame = content == null ? Top : _frames.LastOrDefault(f => f.Content == content);
        if (frame == null) return;
        var wasTop = frame == Top;
        _frames.Remove(frame);
        if (wasTop)
        {
            if (Top is { } under) Show(under, fade: false);
            else
            {
                _cancel = null;
                Motion.Fade(this, 0, Motion.Hide, () => { if (_frames.Count == 0) { Visibility = Visibility.Collapsed; _card.Child = null; } });
            }
            try { frame.FocusBack?.Focus(FocusState.Programmatic); } catch { /* the element is gone */ }
        }
        // A dialog under the top one closed by itself: what would have got its focus back is passed to the dialog above it.
        else if (_frames.FirstOrDefault(f => f.FocusBack != null && IsInside(f.FocusBack, frame.Content)) is { } above) above.FocusBack = frame.FocusBack;
        frame.Tcs.TrySetResult(result);
    }

    private static bool IsInside(DependencyObject element, UIElement container)
    {
        for (var x = element; x != null; x = VisualTreeHelper.GetParent(x)) if (x == container) return true;
        return false;
    }

    /// <summary>A message with one "OK" button.</summary>
    public Task Info(string heading, string text) => ChooseCore(true, heading, text, L.T("common.got_it"));

    /// <summary>A question with buttons; returns the index of the clicked one (-1: closed without a choice). The first button is primary.</summary>
    public Task<int> Choose(string heading, string text, params string[] buttons) => ChooseCore(false, heading, text, buttons);

    /// <summary>A question with its own buttons only, without "Cancel" (-1: closed by Esc). <paramref name="width"/> is the card width.</summary>
    public Task<int> Ask(string heading, string text, double width, params string[] buttons)
    {
        _nextWidth = width;
        return ChooseCore(false, heading, text, buttons, cancel: false);
    }

    private Task<int> ChooseCore(bool info, string heading, string text, params string[] buttons) => ChooseCore(info, heading, text, buttons, !info);

    private Task<int> ChooseCore(bool info, string heading, string text, string[] buttons, bool cancel)
    {
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(Heading(heading));
        stack.Children.Add(new TextBlock
        {
            Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
            Margin = new Thickness(0, 0, 0, 18),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        string[] texts = cancel ? [.. buttons, L.T("common.cancel")] : buttons;
        TaskCompletionSource<object?>? tcs = null;
        for (var i = 0; i < texts.Length; i++)
        {
            var index = i;
            var cancelButton = cancel && i == texts.Length - 1;
            row.Children.Add(ButtonOf(texts[i], i == 0, () => Finish(cancelButton ? -1 : index)));
        }
        stack.Children.Add(row);
        return Run(stack, t => tcs = t, () => (object)-1, dismissOnClick: info).ContinueWith(t => (int)(t.Result ?? -1));
    }

    /// <summary>
    /// "Bookmark" / "Folder" dialog: name and address. Delete is the button on the left (if allowed).
    /// <paramref name="icons"/>: icon choice (for a site bookmark, in the "Edit" dialog).
    /// </summary>
    public Task<BookmarkInput> Bookmark(string heading, string title, string? url, bool isFolder, bool canDelete, IconPicker? icons = null)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        var titleBox = Field(stack, L.T("common.name"), title);
        TextBox? urlBox = isFolder ? null : Field(stack, L.T("common.address"), url ?? "");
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
        if (canDelete) buttons.Children.Add(ButtonOf(L.T("common.delete"), false, () => Finish(new BookmarkInput(false, true, "", null))));
        right.Children.Add(ButtonOf(L.T("common.save"), true, Save));
        right.Children.Add(ButtonOf(L.T("common.cancel"), false, () => Finish(new BookmarkInput(false, false, "", null))));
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

    /// <summary>Own content with a "Close" button (bookmark import and export).</summary>
    public Task Custom(string heading, FrameworkElement body, string? closeText = null)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        stack.Children.Add(body);
        var close = ButtonOf(closeText ?? L.T("common.close"), false, () => Finish(null));
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 14, 0, 0);
        stack.Children.Add(close);
        return Run(stack, _ => { }, () => (object?)null, dismissOnClick: true).ContinueWith(_ => { });
    }

    /// <summary>A progress window without buttons (data export and import): the caller changes the text, <c>close</c> closes it.</summary>
    public (TextBlock Status, Action Close) Progress(string heading, string text)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        var status = new TextBlock
        {
            Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Look.PopupMuted), FontFamily = Look.UiFont,
            Margin = new Thickness(0, 0, 0, 8),
        };
        stack.Children.Add(status);
        _nextWidth = 420;
        _ = Run(stack, _ => { }, () => (object?)null, canCancel: () => false);
        return (status, () => Finish(null, stack));
    }

    /// <summary>The next question is about a page, not the profile: <see cref="Dismiss"/> with keepPages does not close it.</summary>
    public DialogHost ForPage()
    {
        _nextOfPage = true;
        return this;
    }

    /// <summary>Close everything open (for example, a profile is closing): each dialog as "Cancel".</summary>
    /// <param name="keepPages">Page questions (<see cref="ForPage"/>) stay: in an incognito window pages survive a profile switch.</param>
    public void Dismiss(bool keepPages = false)
    {
        while (_frames.LastOrDefault(f => !keepPages || !f.OfPage) is { } frame) Finish(frame.OnCancel(), frame.Content);
    }

    /// <summary>A wrong value in a field gets a red border (as in the WPF version); on editing the text the border is normal.</summary>
    private static void MarkInvalid(TextBox box, bool bad)
    {
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
            if (box.Resources.TryGetValue("TextControlBorderBrush" + state, out var v) && v is SolidColorBrush brush)
                brush.Color = bad ? Color.FromArgb(255, 0xE0, 0x55, 0x55) : state == "Focused" ? Look.PopupMuted : Look.Line2;
    }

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
            box.Resources["TextControlBorderBrush" + state] = new SolidColorBrush(state == "Focused" ? Look.PopupMuted : Look.Line2);
            box.Resources["TextControlForeground" + state] = new SolidColorBrush(Look.Text);
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1);
        box.TextChanged += (_, _) => MarkInvalid(box, false);
        box.CornerRadius = new CornerRadius(6);
        var holder = new Border { Margin = new Thickness(0, 0, 0, 12), Child = box };
        parent.Children.Add(holder);
        return box;
    }
}

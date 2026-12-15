using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MyBrowser;

/// <summary>
/// Тень под другим окном: отдельное прозрачное окно чуть больше своего хозяина, щелчки проходят сквозь него.
/// Ставится в стопке окон сразу под хозяином, поэтому никогда его не перекрывает.
/// </summary>
public sealed class ShadowWindow : Window
{
    private readonly DropShadowEffect _effect = new() { ShadowDepth = 0, Color = Colors.Black, RenderingBias = RenderingBias.Performance };
    private readonly FrameworkElement _shape;
    private double _size;

    /// <param name="shape">Фигура, по которой отбрасывается тень (её саму не видно — она под хозяином).</param>
    public ShadowWindow(FrameworkElement shape)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Left = Top = -10000;
        Width = Height = 10;
        Title = "MyBrowser — тень";

        _shape = shape;
        _shape.Effect = _effect;
        Content = _shape;
        SourceInitialized += (_, _) => Native.MakeClickThrough(this);
    }

    public FrameworkElement Shape => _shape;

    /// <summary>Тень на экране (или появится в следующем кадре).</summary>
    public bool Showing => _visible || _pendingReveal != null;

    private bool _visible;
    private bool _created;
    private int _gen;
    private EventHandler? _pendingReveal;
    private Native.RECT _placed;

    /// <summary>Есть ли что показывать при этих настройках.</summary>
    public bool Enabled => _size >= 1 && _effect.Opacity > 0.01;

    /// <param name="inset">Насколько фигура тени меньше хозяина с каждой стороны: так она не выглядывает из-под его краёв и скруглений.</param>
    public void Configure(double opacity, double size, double inset = 0)
    {
        _size = Math.Clamp(size, 0, 150);
        _effect.Opacity = Math.Clamp(opacity, 0, 1);
        _effect.BlurRadius = _size;
        _shape.Margin = new Thickness(_size + inset);
    }

    /// <summary>
    /// Прячет тень. Окно не прячется по-настоящему, а скрывается средствами Windows (DWM cloak): обычный показ окна
    /// (Show) ставит его поверх всех, и сплошная чёрная фигура тени на кадр-другой ложилась на своё же окно —
    /// панель или попап мигали чёрным.
    /// </summary>
    public void Conceal()
    {
        _gen++;
        CancelReveal();
        if (!_visible) return;
        _visible = false;
        Native.Cloak(this, true);
    }

    /// <summary>Обводит прямоугольник хозяина (в пикселях) и встаёт в стопке окон сразу под окном <paramref name="above"/>.</summary>
    public void Cover(Native.RECT owner, double scale, IntPtr above)
    {
        if (!Enabled)
        {
            Conceal();
            return;
        }
        EnsureCreated();

        var pad = (int)Math.Ceiling(_size * scale);
        var rect = new Native.RECT
        {
            Left = owner.Left - pad, Top = owner.Top - pad, Right = owner.Right + pad, Bottom = owner.Bottom + pad,
        };
        // Место и размер те же — только подтверждаем место в стопке окон (дёшево): перемещение прозрачного окна — перерисовка всей тени.
        if (rect.Equals(_placed))
        {
            Native.RestackBelow(this, above);
            if (!Showing) Reveal(nextFrame: false);
            return;
        }
        _placed = rect;

        // Размер задаём только через SetWindowPos (WPF подхватит его сам); раньше ещё и Width/Height — окно менялось дважды.
        Native.PlaceBelow(this, above, rect.Left, rect.Top, rect.Width, rect.Height);
        // Скрытую тень на новом месте показываем через кадр, когда WPF её перерисовал: иначе на кадр была бы видна
        // прошлая картинка (другого размера и в другом месте).
        if (!_visible) Reveal(nextFrame: true);
    }

    /// <summary>Окно создаётся и показывается для WPF один раз — сразу скрытым и далеко за экраном.</summary>
    private void EnsureCreated()
    {
        if (_created) return;
        _created = true;
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        Native.Cloak(this, true);
        Show();
    }

    /// <summary>Снимает скрытие. Место в стопке окон уже задано — показ его не меняет (в отличие от Show).</summary>
    private void Reveal(bool nextFrame)
    {
        CancelReveal();
        var gen = ++_gen;
        if (!nextFrame)
        {
            _visible = true;
            Native.Cloak(this, false);
            return;
        }
        var frames = 0;
        _pendingReveal = (_, _) =>
        {
            if (++frames < 2) return;
            CancelReveal();
            if (gen != _gen) return;
            _visible = true;
            Native.Cloak(this, false);
        };
        CompositionTarget.Rendering += _pendingReveal;
    }

    private void CancelReveal()
    {
        if (_pendingReveal == null) return;
        CompositionTarget.Rendering -= _pendingReveal;
        _pendingReveal = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelReveal();
        base.OnClosed(e);
    }
}

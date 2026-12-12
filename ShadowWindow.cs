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

    /// <summary>Обводит прямоугольник хозяина (в пикселях) и встаёт в стопке окон сразу под окном <paramref name="above"/>.</summary>
    public void Cover(Native.RECT owner, double scale, IntPtr above)
    {
        if (!Enabled)
        {
            if (IsVisible) Hide();
            return;
        }

        var pad = (int)Math.Ceiling(_size * scale);
        var rect = new Native.RECT
        {
            Left = owner.Left - pad, Top = owner.Top - pad, Right = owner.Right + pad, Bottom = owner.Bottom + pad,
        };
        // Место и размер те же — только подтверждаем место в стопке окон (дёшево): перемещение прозрачного окна — перерисовка всей тени.
        if (IsVisible && rect.Equals(_placed))
        {
            Native.RestackBelow(this, above);
            return;
        }
        _placed = rect;

        // Размер задаём только через SetWindowPos (WPF подхватит его сам); раньше ещё и Width/Height — окно менялось дважды.
        // Сначала ставим на место, потом показываем: иначе тень на кадр мелькала там, где была в прошлый раз.
        Native.PlaceBelow(this, above, rect.Left, rect.Top, rect.Width, rect.Height);
        if (IsVisible) return;
        Show();
        Native.PlaceBelow(this, above, rect.Left, rect.Top, rect.Width, rect.Height); // показ мог поднять её над хозяином
    }

    private Native.RECT _placed;
}

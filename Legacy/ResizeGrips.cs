using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Невидимые полоски вдоль краёв окна сервиса, снаружи него: за них окно тянут, как за обычную рамку.
/// У самого окна рамки нет совсем (от неё в углах оставались светлые точки), а страница внутри — отдельное окно
/// и перекрыла бы любые «ручки» внутри. Поэтому ручки — свои маленькие окна вокруг.
/// </summary>
public sealed class ResizeGrips
{
    private const double Thickness = 6, Corner = 14;

    private readonly Window _owner;
    private readonly Grip[] _grips;
    private readonly Func<double> _scale;

    /// <summary>Тянут за край: новый прямоугольник окна в пикселях.</summary>
    public event Action<Native.RECT>? Resizing;

    /// <summary>Отпустили край.</summary>
    public event Action? Resized;

    public (int Width, int Height) MinSize { get; set; }

    public ResizeGrips(Window owner, Func<double> scale)
    {
        _owner = owner;
        _scale = scale;
        _grips = [new Grip(this, -1, 0), new Grip(this, 1, 0), new Grip(this, 0, -1), new Grip(this, 0, 1)];
    }

    /// <summary>Ставит полоски вокруг прямоугольника окна (пиксели).</summary>
    public void Follow(Native.RECT r)
    {
        var t = (int)Math.Round(Thickness * _scale());
        // Окно не сдвинулось и полоски на месте — четыре лишних SetWindowPos не нужны.
        if (_placed && r.Equals(_last) && t == _lastThickness && _grips.All(g => g.IsVisible)) return;
        _placed = true;
        _last = r;
        _lastThickness = t;
        foreach (var g in _grips)
        {
            var (x, y, w, h) = (g.Dx, g.Dy) switch
            {
                (-1, _) => (r.Left - t, r.Top, t, r.Height),
                (1, _) => (r.Right, r.Top, t, r.Height),
                (_, -1) => (r.Left - t, r.Top - t, r.Width + 2 * t, t),
                _ => (r.Left - t, r.Bottom, r.Width + 2 * t, t),
            };
            g.Place(x, y, w, h);
        }
    }

    private Native.RECT _last;
    private int _lastThickness;
    private bool _placed;

    public void Hide()
    {
        _placed = false;
        foreach (var g in _grips) if (g.IsVisible) g.Hide();
    }

    public void Close()
    {
        _placed = false;
        foreach (var g in _grips) g.Close();
    }

    private sealed class Grip : Window
    {
        private readonly ResizeGrips _set;
        public readonly int Dx, Dy;
        private bool _dragging;
        private Native.POINT _start;
        private Native.RECT _from;
        private int _cx, _cy; // какой край/угол тянут

        public Grip(ResizeGrips set, int dx, int dy)
        {
            _set = set;
            Dx = dx;
            Dy = dy;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            // Почти прозрачный фон: у полностью прозрачных точек щелчок проходит сквозь окно.
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Left = Top = -10000;
            Width = Height = 1;
            Title = "MyBrowser — край окна";
            SourceInitialized += (_, _) => Native.MakeNoActivate(this);

            MouseMove += (_, _) => { if (_dragging) Drag(); else UpdateCursor(); };
            MouseLeftButtonDown += (_, _) =>
            {
                (_cx, _cy) = Edges();
                _start = Native.Cursor();
                _from = Native.WindowRect(_set._owner);
                _dragging = CaptureMouse();
            };
            MouseLeftButtonUp += (_, _) =>
            {
                if (!_dragging) return;
                _dragging = false;
                ReleaseMouseCapture();
                _set.Resized?.Invoke();
            };
            LostMouseCapture += (_, _) => _dragging = false;
        }

        public void Place(int x, int y, int w, int h)
        {
            if (!IsVisible)
            {
                Owner ??= _set._owner; // свои окна Windows держит над окном-хозяином
                Show();
            }
            Native.MoveOnly(this, x, y, w, h);
        }

        /// <summary>Край или угол под курсором: у концов полоски — угол.</summary>
        private (int X, int Y) Edges()
        {
            var p = Native.Cursor();
            var r = Native.WindowRect(this);
            var c = (int)Math.Round(Corner * _set._scale());
            if (Dx != 0)
            {
                var y = p.Y < r.Top + c ? -1 : p.Y > r.Bottom - c ? 1 : 0;
                return (Dx, y);
            }
            var x = p.X < r.Left + c ? -1 : p.X > r.Right - c ? 1 : 0;
            return (x, Dy);
        }

        private void UpdateCursor()
        {
            var (x, y) = Edges();
            Cursor = (x, y) switch
            {
                (0, _) => Cursors.SizeNS,
                (_, 0) => Cursors.SizeWE,
                _ when x == y => Cursors.SizeNWSE,
                _ => Cursors.SizeNESW,
            };
        }

        private void Drag()
        {
            var p = Native.Cursor();
            int mx = p.X - _start.X, my = p.Y - _start.Y;
            var min = _set.MinSize;
            int l = _from.Left, t = _from.Top, r = _from.Right, b = _from.Bottom;
            if (_cx < 0) l = Math.Min(_from.Left + mx, r - min.Width);
            if (_cx > 0) r = Math.Max(_from.Right + mx, l + min.Width);
            if (_cy < 0) t = Math.Min(_from.Top + my, b - min.Height);
            if (_cy > 0) b = Math.Max(_from.Bottom + my, t + min.Height);
            _set.Resizing?.Invoke(new Native.RECT { Left = l, Top = t, Right = r, Bottom = b });
        }
    }
}

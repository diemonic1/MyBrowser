using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using WinRT;
using WC = Windows.UI.Composition;

namespace MyBrowser.Next;

/// <summary>
/// Glass over a page. The picture of a page is drawn by Windows, not by WinUI: a blur made in WinUI sees black in its place. So the blur is put where
/// the page is: the engine gets our own visual to draw into, and the glass lies above it, still under everything of WinUI.
/// The page itself knows nothing, and the blur follows video and scrolling on its own (docs/ARCHITECTURE.md, item "Glass").
/// While the setting is off, pages are left as WinUI made them.
/// </summary>
internal static class PageGlass
{
    private static readonly Guid ControllerInterop = new("8e9922ce-9c80-42e6-bad7-fcebf291a495"); // ICoreWebView2CompositionControllerInterop
    private static readonly Guid CompositionTarget = new("a1bea8ba-d726-4663-8129-6b5e7927ffa6"); // Windows.UI.Composition.ICompositionTarget
    private static readonly Guid VisualFace = new("117e202d-a859-4c89-873b-c2aa566788e3"); // Windows.UI.Composition.IVisual
    private static readonly Guid Unknown = new("00000000-0000-0000-c000-000000000046");

    [StructLayout(LayoutKind.Sequential)] private struct QueueOptions { public int Size, Thread, Apartment; }
    [DllImport("CoreMessaging.dll")] private static extern int CreateDispatcherQueueController(QueueOptions options, out nint controller);

    /// <summary>What is put into a page: the engine draws into <see cref="Page"/>, the glass is in <see cref="Panes"/>.</summary>
    private sealed record Layer(WC.ContainerVisual Page, WC.ContainerVisual Panes);

    private static readonly Dictionary<PageView, Layer?> All = [];
    /// <summary>Pages where it did not work out: cards over them stay opaque, no new attempts until the setting is changed.</summary>
    private static readonly HashSet<PageView> Failed = [];
    private static WC.Compositor? _compositor;

    /// <summary>Pages attached to the engine: the others have no picture yet.</summary>
    public static IEnumerable<PageView> Pages => All.Keys;

    public static void Attached(PageView view)
    {
        All[view] = null;
        if (Glass.On) IsReady(view);
    }

    public static void Closed(PageView view)
    {
        All.Remove(view);
        Failed.Remove(view);
    }

    /// <summary>The setting was turned on: prepare the open pages now, not when the first popup appears.</summary>
    public static void WireAll()
    {
        Failed.Clear();
        if (!Glass.On) return;
        foreach (var view in All.Keys.ToList()) IsReady(view);
    }

    /// <summary>Whether the page can have glass over it. WinUI may give a page a new place to draw (moved to another window): then it is prepared again.</summary>
    public static unsafe bool IsReady(PageView view)
    {
        if (!All.TryGetValue(view, out var layer) || Failed.Contains(view) || view.Compositing is not { } controller) return false;
        try
        {
            using var face = ((IWinRTObject)controller).NativeObject.As<WinRT.Interop.IUnknownVftbl>(ControllerInterop);
            var table = *(nint**)face.ThisPtr; // IUnknown (0–2), AutomationProvider (3), RootVisualTarget: get (4), put (5)
            nint target;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)table[4])(face.ThisPtr, &target));
            if (target == 0) return false;
            try
            {
                if (layer != null && Same(target, layer.Page)) return true;
                All[view] = null;
                if (Marshal.QueryInterface(target, in CompositionTarget, out var link) < 0) return false;
                try { All[view] = Wire(face.ThisPtr, link); }
                finally { Marshal.Release(link); }
                return true;
            }
            finally { Marshal.Release(target); }
        }
        catch (Exception ex)
        {
            Failed.Add(view);
            Journal.Log(ex);
            return false;
        }
    }

    private static bool Same(nint target, WC.Visual visual)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(target, in Unknown, out var a));
        Marshal.Release(a);
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)visual).NativeObject.ThisPtr, in Unknown, out var b));
        Marshal.Release(b);
        return a == b;
    }

    private static unsafe Layer Wire(nint controller, nint link)
    {
        if (_compositor == null)
        {
            if (Windows.System.DispatcherQueue.GetForCurrentThread() == null)
                Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new QueueOptions { Size = 12, Thread = 2 /* this one */ }, out _));
            _compositor = new WC.Compositor();
        }
        var c = _compositor;
        var (root, page, panes) = (c.CreateContainerVisual(), c.CreateContainerVisual(), c.CreateContainerVisual());
        root.RelativeSizeAdjustment = page.RelativeSizeAdjustment = Vector2.One;
        root.Children.InsertAtTop(page);
        root.Children.InsertAtTop(panes);
        using var rootFace = ((IWinRTObject)root).NativeObject.As<WinRT.Interop.IUnknownVftbl>(VisualFace);
        // First the engine leaves the place, then we take it: the other way round access is denied.
        var table = *(nint**)controller;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)table[5])(controller, ((IWinRTObject)page).NativeObject.ThisPtr));
        var place = *(nint**)link; // IInspectable (0–5), Root: get (6), put (7)
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)place[7])(link, rootFace.ThisPtr));
        return new Layer(page, panes);
    }

    /// <summary>One more glass over the page; the page must be ready (<see cref="IsReady"/>).</summary>
    public static Pane Add(PageView view) => new(view, All[view]!.Panes);

    /// <summary>The glass of one card over one page.</summary>
    internal sealed class Pane
    {
        private readonly PageView _view;
        private readonly WC.ContainerVisual _parent, _group;
        private readonly WC.SpriteVisual _sprite;
        private readonly WC.CompositionRoundedRectangleGeometry _shape;

        public Pane(PageView view, WC.ContainerVisual parent)
        {
            (_view, _parent) = (view, parent);
            var c = parent.Compositor;
            var brush = c.CreateEffectFactory(Glass.Effect(new WC.CompositionEffectSourceParameter("under"), Glass.Blur * Scale)).CreateBrush();
            brush.SetSourceParameter("under", c.CreateBackdropBrush());
            _shape = c.CreateRoundedRectangleGeometry();
            _sprite = c.CreateSpriteVisual();
            _sprite.Brush = brush;
            _sprite.Clip = c.CreateGeometricClip(_shape);
            _group = c.CreateContainerVisual(); // shifts; opacity only on the sprite: a semi-transparent group would hide the page from the blur
            _group.Children.InsertAtTop(_sprite);
            parent.Children.InsertAtTop(_group);
        }

        /// <summary>The picture of a page is in screen pixels.</summary>
        private float Scale => (float)(_view.XamlRoot?.RasterizationScale ?? 1);

        /// <summary>Where the card is, from the corner of the page. The glass is only within the page: past its edge the blur would take in darkness.</summary>
        public void Place(Rect card, double radius)
        {
            var part = new Rect(0, 0, _view.ActualWidth, _view.ActualHeight);
            part.Intersect(card);
            if (part.IsEmpty) return;
            var k = Scale;
            _sprite.Offset = new Vector3((float)part.X * k, (float)part.Y * k, 0);
            _sprite.Size = new Vector2((float)part.Width * k, (float)part.Height * k);
            _shape.Offset = new Vector2((float)(card.X - part.X) * k, (float)(card.Y - part.Y) * k);
            _shape.Size = new Vector2((float)card.Width * k, (float)card.Height * k);
            _shape.CornerRadius = new Vector2((float)radius * k);
        }

        public void Fade(float to, TimeSpan time) => GlassMotion.Fade(_sprite, to, time);
        public void Shift(Vector3 to, TimeSpan time) => GlassMotion.Shift(_group, to * Scale, time);

        public void Remove()
        {
            try { _parent.Children.Remove(_group); }
            catch { /* the page was closed together with its visuals */ }
        }
    }
}

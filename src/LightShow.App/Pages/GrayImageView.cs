using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>Shows a camera picture, in colour if it has one, scaled to fit. The mouse wheel (or two fingers) zooms, a
/// drag moves the zoomed picture. <see cref="Lights"/> are drawn on it as circles; with a <see cref="MoveCommand"/> and
/// <see cref="IsLiningUp"/> the drag and the wheel move and scale those instead.</summary>
public sealed class GrayImageView : Control
{
    private const double ClickSlop = 6; // a press that moves less is a click

    public static readonly StyledProperty<GrayImage?> SourceProperty = AvaloniaProperty.Register<GrayImageView, GrayImage?>(nameof(Source));
    public GrayImage? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Run with the picture's pixel (a <see cref="Vector2"/>) the user clicked.</summary>
    public static readonly StyledProperty<ICommand?> ClickCommandProperty = AvaloniaProperty.Register<GrayImageView, ICommand?>(nameof(ClickCommand));
    public ICommand? ClickCommand { get => GetValue(ClickCommandProperty); set => SetValue(ClickCommandProperty, value); }

    /// <summary>The scanned lights to draw on the picture, or null.</summary>
    public static readonly StyledProperty<IReadOnlyList<OverlayLight>?> LightsProperty = AvaloniaProperty.Register<GrayImageView, IReadOnlyList<OverlayLight>?>(nameof(Lights));
    public IReadOnlyList<OverlayLight>? Lights { get => GetValue(LightsProperty); set => SetValue(LightsProperty, value); }

    public static readonly StyledProperty<bool> ShowLightsProperty = AvaloniaProperty.Register<GrayImageView, bool>(nameof(ShowLights), true);
    public bool ShowLights { get => GetValue(ShowLightsProperty); set => SetValue(ShowLightsProperty, value); }

    /// <summary>Run with a <see cref="Similarity2D"/> in picture pixels by which the user moved the lights.</summary>
    public static readonly StyledProperty<ICommand?> MoveCommandProperty = AvaloniaProperty.Register<GrayImageView, ICommand?>(nameof(MoveCommand));
    public ICommand? MoveCommand { get => GetValue(MoveCommandProperty); set => SetValue(MoveCommandProperty, value); }

    public static readonly StyledProperty<bool> IsLiningUpProperty = AvaloniaProperty.Register<GrayImageView, bool>(nameof(IsLiningUp));
    public bool IsLiningUp { get => GetValue(IsLiningUpProperty); set => SetValue(IsLiningUpProperty, value); }

    private WriteableBitmap? _bitmap;
    private byte[] _bgra = [];
    private double _zoom = 1, _pinched = 1;
    private Avalonia.Vector _pan;
    private Point? _pressed, _last;
    private bool _dragging;

    static GrayImageView()
    {
        AffectsRender<GrayImageView>(SourceProperty, LightsProperty, ShowLightsProperty);
        ClipToBoundsProperty.OverrideDefaultValue<GrayImageView>(true);
    }

    public GrayImageView()
    {
        GestureRecognizers.Add(new PinchGestureRecognizer());
        AddHandler(PinchEvent, (_, e) =>
        {
            (_pressed, _last) = (null, null); // two fingers: no click and no drag
            Scale(e.ScaleOrigin, e.Scale / _pinched);
            _pinched = e.Scale;
            e.Handled = true;
        });
        AddHandler(PinchEndedEvent, (_, _) => _pinched = 1);
    }

    // ----- where the picture is in the control -----

    /// <summary>Control units per picture pixel, and where the picture's top left corner is.</summary>
    private (double Scale, Point Origin)? Shown()
    {
        if (Source is not { Width: > 0, Height: > 0 } src || Bounds.Width <= 0 || Bounds.Height <= 0) return null;
        double scale = Math.Min(Bounds.Width / src.Width, Bounds.Height / src.Height) * _zoom;
        return (scale, new Point((Bounds.Width - src.Width * scale) / 2 + _pan.X, (Bounds.Height - src.Height * scale) / 2 + _pan.Y));
    }

    /// <summary>The picture's pixel under a point of the control, or null outside the picture.</summary>
    public Vector2? PixelAt(Point p) =>
        PixelUnder(p) is { } at && at.X >= -0.5f && at.Y >= -0.5f && at.X < Source!.Width - 0.5f && at.Y < Source.Height - 0.5f ? at : null;

    private Vector2? PixelUnder(Point p) =>
        Shown() is var (scale, origin) ? new Vector2((float)((p.X - origin.X) / scale) - 0.5f, (float)((p.Y - origin.Y) / scale) - 0.5f) : null;

    /// <summary>The point of the control that shows a pixel of the picture.</summary>
    public Point? PointOf(Vector2 pixel) =>
        Shown() is var (scale, origin) ? new Point(origin.X + (pixel.X + 0.5) * scale, origin.Y + (pixel.Y + 0.5) * scale) : null;

    // ----- moving and scaling: the lights while lining up, else the picture -----

    private void Move(Similarity2D by)
    {
        if (MoveCommand is { } command && command.CanExecute(by)) command.Execute(by);
    }

    private void Scale(Point at, double by)
    {
        if (!(by > 0) || !double.IsFinite(by) || PixelUnder(at) is not { } pixel) return;
        if (IsLiningUp)
        {
            Move(Similarity2D.About(pixel, (float)by));
            return;
        }
        _zoom = Math.Clamp(_zoom * by, 1, 12);
        Pan(PointOf(pixel) is { } now ? at - now : default); // what is under the pointer stays there
    }

    private void Pan(Avalonia.Vector by)
    {
        if (Shown() is not var (scale, _)) return;
        // The picture's edge does not come further in than the control's middle needs it to.
        double x = Math.Max(0, (Source!.Width * scale - Bounds.Width) / 2), y = Math.Max(0, (Source.Height * scale - Bounds.Height) / 2);
        _pan = new Avalonia.Vector(Math.Clamp(_pan.X + by.X, -x, x), Math.Clamp(_pan.Y + by.Y, -y, y));
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Source == null || e.Delta.Y == 0) return;
        Scale(e.GetPosition(this), Math.Pow(IsLiningUp ? 1.03 : 1.2, e.Delta.Y));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        (_pressed, _last, _dragging) = (e.GetPosition(this), e.GetPosition(this), false);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pressed is not { } from || _last is not { } last) return;
        var now = e.GetPosition(this);
        if (!_dragging && Point.Distance(from, now) < ClickSlop) return;
        _dragging = true;
        _last = now;
        if (!IsLiningUp) Pan(now - last);
        else if (Shown() is var (scale, _))
            Move(new Similarity2D(1, 0, new Vector2((float)((now.X - last.X) / scale), (float)((now.Y - last.Y) / scale))));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        bool click = _pressed != null && !_dragging && e.InitialPressMouseButton == MouseButton.Left;
        (_pressed, _last) = (null, null);
        if (click && PixelAt(e.GetPosition(this)) is { } pixel && ClickCommand is { } command && command.CanExecute(pixel)) command.Execute(pixel);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        (_pressed, _last) = (null, null);
    }

    // ----- drawing -----

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) Pan(default); // the zoomed picture stays inside
        if (change.Property != SourceProperty) return;
        if (Source is not { Width: > 0, Height: > 0 } src)
        {
            (_zoom, _pan) = (1, default); // the camera is off: the next picture fits again
            return;
        }

        if (_bitmap == null || _bitmap.PixelSize.Width != src.Width || _bitmap.PixelSize.Height != src.Height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(src.Width, src.Height), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            _bgra = new byte[src.Width * 4];
            (_zoom, _pan) = (1, default);
        }
        using var fb = _bitmap.Lock();
        for (int y = 0; y < src.Height; y++)
        {
            if (src.Bgra is { } color) Marshal.Copy(color, y * _bgra.Length, fb.Address + y * fb.RowBytes, _bgra.Length);
            else
            {
                for (int x = 0; x < src.Width; x++)
                {
                    byte v = src.Pixels[y * src.Width + x];
                    _bgra[4 * x] = _bgra[4 * x + 1] = _bgra[4 * x + 2] = v;
                    _bgra[4 * x + 3] = 255;
                }
                Marshal.Copy(_bgra, 0, fb.Address + y * fb.RowBytes, _bgra.Length);
            }
        }
    }

    // As in the lists of the advanced steps: green measured, orange uncertain, red not seen, blue placed by hand.
    private static readonly IPen Measured = new Pen(Brushes.LimeGreen, 1.5).ToImmutable(), Uncertain = new Pen(Brushes.Orange, 1.5).ToImmutable(),
        Unseen = new Pen(Brushes.Red, 1.5, DashStyle.Dash).ToImmutable(), Manual = new Pen(Brushes.DeepSkyBlue, 1.5).ToImmutable(),
        Asked = new Pen(Brushes.White, 3).ToImmutable();

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // the wheel and drags work beside the picture too
        if (_bitmap == null || Shown() is not var (scale, origin)) return;
        context.DrawImage(_bitmap, new Rect(origin, new Size(_bitmap.PixelSize.Width * scale, _bitmap.PixelSize.Height * scale)));
        if (!ShowLights || Lights is not { } lights) return;
        foreach (var l in lights)
            if (PointOf(l.Pixel) is { } at)
                context.DrawEllipse(null, l.IsSelected ? Asked : l.Status switch
                {
                    LedStatus.Measured => Measured, LedStatus.Uncertain => Uncertain, LedStatus.Manual => Manual, _ => Unseen,
                }, at, l.IsSelected ? 12 : 7, l.IsSelected ? 12 : 7);
    }
}

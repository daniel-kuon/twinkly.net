using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Controls;

public enum SliceAxis { X, Y, Z }

/// <summary>A slab perpendicular to an axis, in meters: points inside it stay bright, the rest are dimmed.</summary>
public readonly record struct SlicePlane(SliceAxis Axis, float Position, float Thickness);

/// <summary>A camera pose to draw as a wireframe pyramid (a scan stop). Meters; field of view in radians; aspect = width / height.</summary>
public readonly record struct CameraFrustum(Vector3 Position, Vector3 Forward, Vector3 Up, float VerticalFieldOfView, float Aspect);

/// <summary>One step of dragging the selected point (<see cref="PointCloudView.DragCommand"/>).</summary>
/// <param name="Delta">Movement in the view's screen plane since the last step, in meters.</param>
/// <param name="Start">The first step of a drag gesture.</param>
public readonly record struct PointDrag(Vector3 Delta, bool Start);

/// <summary>3D view of LED positions (meters, +Y up) as depth-sorted glowing dots.
/// Drag orbits, right/middle drag or two fingers pan, wheel or pinch zooms, tap selects, double tap re-frames.
/// Assign a new list to <see cref="Positions"/> when positions change. <see cref="Colors"/> may be replaced, or
/// mutated in place followed by <see cref="Visual.InvalidateVisual"/>. Render allocates no objects of its own per point (brushes and buffers are cached).</summary>
public class PointCloudView : Control
{
    public static readonly StyledProperty<IReadOnlyList<Vector3>?> PositionsProperty =
        AvaloniaProperty.Register<PointCloudView, IReadOnlyList<Vector3>?>(nameof(Positions));
    public static readonly StyledProperty<IReadOnlyList<Rgb>?> ColorsProperty =
        AvaloniaProperty.Register<PointCloudView, IReadOnlyList<Rgb>?>(nameof(Colors));
    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<PointCloudView, int>(nameof(SelectedIndex), -1, defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<IReadOnlyList<CameraFrustum>?> FrustumsProperty =
        AvaloniaProperty.Register<PointCloudView, IReadOnlyList<CameraFrustum>?>(nameof(Frustums));
    public static readonly StyledProperty<SlicePlane?> SlicePlaneProperty =
        AvaloniaProperty.Register<PointCloudView, SlicePlane?>(nameof(SlicePlane));
    public static readonly StyledProperty<CoordinateUnit> DisplayUnitProperty =
        AvaloniaProperty.Register<PointCloudView, CoordinateUnit>(nameof(DisplayUnit), CoordinateUnit.Meters);
    public static readonly StyledProperty<ViewCamera> CameraProperty =
        AvaloniaProperty.Register<PointCloudView, ViewCamera>(nameof(Camera), ViewCamera.Default, defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<System.Windows.Input.ICommand?> DragCommandProperty =
        AvaloniaProperty.Register<PointCloudView, System.Windows.Input.ICommand?>(nameof(DragCommand));
    public static readonly StyledProperty<double> PointSizeProperty =
        AvaloniaProperty.Register<PointCloudView, double>(nameof(PointSize), 3.0);
    public static readonly StyledProperty<bool> GlowProperty =
        AvaloniaProperty.Register<PointCloudView, bool>(nameof(Glow), true);
    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<PointCloudView, IBrush?>(nameof(Background), new ImmutableSolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12)));

    /// <summary>LED positions in meters.</summary>
    public IReadOnlyList<Vector3>? Positions { get => GetValue(PositionsProperty); set => SetValue(PositionsProperty, value); }
    /// <summary>One linear color per position (live effect colors, or scan status colors). Missing entries draw white.</summary>
    public IReadOnlyList<Rgb>? Colors { get => GetValue(ColorsProperty); set => SetValue(ColorsProperty, value); }
    /// <summary>Index of the ringed point, -1 for none. Set by a tap; binds two-way by default.</summary>
    public int SelectedIndex { get => GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }
    public IReadOnlyList<CameraFrustum>? Frustums { get => GetValue(FrustumsProperty); set => SetValue(FrustumsProperty, value); }
    public SlicePlane? SlicePlane { get => GetValue(SlicePlaneProperty); set => SetValue(SlicePlaneProperty, value); }
    /// <summary>Unit of the axis labels: bounding-box size in meters, or 100 %.</summary>
    public CoordinateUnit DisplayUnit { get => GetValue(DisplayUnitProperty); set => SetValue(DisplayUnitProperty, value); }
    public ViewCamera Camera { get => GetValue(CameraProperty); set => SetValue(CameraProperty, value); }
    /// <summary>If set, a drag that starts on the selected point moves it instead of orbiting: the command gets a
    /// <see cref="PointDrag"/> per pointer move and is expected to move the point (a new <see cref="Positions"/> list).</summary>
    public System.Windows.Input.ICommand? DragCommand { get => GetValue(DragCommandProperty); set => SetValue(DragCommandProperty, value); }
    /// <summary>Dot radius in pixels for a point at the camera target's depth.</summary>
    public double PointSize { get => GetValue(PointSizeProperty); set => SetValue(PointSizeProperty, value); }
    /// <summary>Draw a translucent halo around lit points (off for flat status dots).</summary>
    public bool Glow { get => GetValue(GlowProperty); set => SetValue(GlowProperty, value); }
    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }

    /// <summary>A tap landed: the index of the point under it, or -1. <see cref="SelectedIndex"/> is already updated.</summary>
    public event EventHandler<int>? PointTapped;

    private const double TapSlop = 6, MouseHitRadius = 10, TouchHitRadius = 24;
    private const float OrbitRadiansPerPixel = 0.008f;
    private const int ColorLevels = 32; // per channel, after gamma

    private static readonly IBrush OffBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x3A, 0x3E, 0x48));
    private static readonly IBrush LabelBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xB0, 0xB6, 0xC2));
    private static readonly IBrush SliceBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x30, 0x4F, 0xC3, 0xF7));
    private static readonly IPen SlicePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0xC0, 0x4F, 0xC3, 0xF7)), 1);
    private static readonly IPen FrustumPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07)), 1);
    private static readonly IPen SelectionPen = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Colors.White), 2);
    private static readonly IPen[] AxisPens =
    [
        new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xE5, 0x73, 0x73)), 1),
        new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x81, 0xC7, 0x84)), 1),
        new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x64, 0xB5, 0xF6)), 1),
    ];

    // ponytail: colors are quantized to 32 levels per channel (after gamma) so brushes can be cached instead of
    // allocated per point per frame; visible only as slight banding on slow fades. Raise ColorLevels if it shows.
    private readonly IBrush?[] _coreBrushes = new IBrush?[ColorLevels * ColorLevels * ColorLevels];
    private readonly IBrush?[] _haloBrushes = new IBrush?[ColorLevels * ColorLevels * ColorLevels];
    private float[] _depth = [], _sx = [], _sy = [];
    private int[] _order = [];
    private Vector3 _min, _max;
    private bool _hasBounds;
    private readonly FormattedText?[] _labels = new FormattedText?[3];
    private readonly Dictionary<int, Point> _pointers = new();
    private Point _pressPosition;
    private bool _moved, _panning, _dragging;

    static PointCloudView()
    {
        AffectsRender<PointCloudView>(PositionsProperty, ColorsProperty, SelectedIndexProperty, FrustumsProperty, SlicePlaneProperty,
            DisplayUnitProperty, CameraProperty, PointSizeProperty, GlowProperty, BackgroundProperty);
        ClipToBoundsProperty.OverrideDefaultValue<PointCloudView>(true);
        FocusableProperty.OverrideDefaultValue<PointCloudView>(true);
    }

    /// <summary>Re-aims the camera at all points, keeping the viewing angle.</summary>
    public void FitToPoints()
    {
        if (_hasBounds) SetCurrentValue(CameraProperty, Camera.Fit(_min, _max));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PositionsProperty)
        {
            bool hadBounds = _hasBounds;
            var points = Positions;
            _hasBounds = points is { Count: > 0 };
            if (_hasBounds)
            {
                _min = _max = points![0];
                for (int i = 1; i < points.Count; i++) { _min = Vector3.Min(_min, points[i]); _max = Vector3.Max(_max, points[i]); }
            }
            Array.Clear(_labels);
            // Frame the points when they first appear; later updates (a scan adding LEDs) must not fight the user's view.
            if (!hadBounds) FitToPoints();
        }
        else if (change.Property == DisplayUnitProperty)
        {
            Array.Clear(_labels);
        }
    }

    // ---- Rendering ----

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width, height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        // Also makes the whole surface hit-testable.
        context.FillRectangle(Background ?? Brushes.Transparent, new Rect(0, 0, width, height));

        var camera = Camera;
        var projection = camera.Projection((float)width, (float)height);
        var slice = SlicePlane;
        if (_hasBounds)
        {
            DrawAxes(context, projection);
            if (slice is { } s) DrawSlice(context, projection, s);
        }
        if (Frustums is { } frustums)
            for (int i = 0; i < frustums.Count; i++) DrawFrustum(context, projection, frustums[i]);
        if (Positions is { Count: > 0 } points) DrawPoints(context, projection, points, camera.Distance, slice);
    }

    private void DrawPoints(DrawingContext context, in ViewProjection projection, IReadOnlyList<Vector3> points, float targetDepth, SlicePlane? slice)
    {
        int n = points.Count;
        if (_depth.Length < n)
        {
            _depth = new float[n]; _order = new int[n]; _sx = new float[n]; _sy = new float[n];
        }
        float w = (float)Bounds.Width, h = (float)Bounds.Height, size = (float)PointSize, margin = size * 12f;
        int visible = 0;
        for (int i = 0; i < n; i++)
        {
            if (!projection.Project(points[i], out var s, out float depth)) continue;
            if (s.X < -margin || s.Y < -margin || s.X > w + margin || s.Y > h + margin) continue;
            _sx[i] = s.X; _sy[i] = s.Y;
            _depth[visible] = -depth; // ascending sort then runs far to near
            _order[visible++] = i;
        }
        Array.Sort(_depth, _order, 0, visible);

        var colors = Colors;
        bool glow = Glow;
        float sliceMin = float.NegativeInfinity, sliceMax = float.PositiveInfinity;
        var axis = SliceAxis.X;
        if (slice is { } sl) { axis = sl.Axis; sliceMin = sl.Position - sl.Thickness / 2f; sliceMax = sl.Position + sl.Thickness / 2f; }

        for (int j = 0; j < visible; j++)
        {
            int i = _order[j];
            float radius = Math.Clamp(size * targetDepth / -_depth[j], 1f, size * 4f);
            var center = new Point(_sx[i], _sy[i]);
            int key = colors is not null && i < colors.Count ? ColorKey(colors[i]) : _coreBrushes.Length - 1;
            if (key == 0)
            {
                context.DrawEllipse(OffBrush, null, center, radius * 0.6, radius * 0.6);
                continue;
            }
            float along = Along(points[i], axis);
            if (slice is not null && (along < sliceMin || along > sliceMax))
            {
                context.DrawEllipse(HaloBrush(key), null, center, radius, radius); // dimmed: outside the slice
                continue;
            }
            if (glow) context.DrawEllipse(HaloBrush(key), null, center, radius * 2.5, radius * 2.5);
            context.DrawEllipse(_coreBrushes[key] ??= new ImmutableSolidColorBrush(KeyColor(key, 0xFF)), null, center, radius, radius);
        }

        int selected = SelectedIndex;
        if (selected >= 0 && selected < n && projection.Project(points[selected], out var sel, out float selDepth))
        {
            // Drawn last, on top: the selection must stay visible behind other LEDs.
            double r = Math.Clamp(size * targetDepth / selDepth, 1f, size * 4f) + 5;
            context.DrawEllipse(null, SelectionPen, new Point(sel.X, sel.Y), r, r);
        }
    }

    private static float Along(Vector3 p, SliceAxis axis) => axis switch { SliceAxis.X => p.X, SliceAxis.Y => p.Y, _ => p.Z };

    /// <summary>Linear 0..1 color → cache index; square root stands in for the sRGB curve.</summary>
    private static int ColorKey(Rgb c)
    {
        return (Level(c.R) * ColorLevels + Level(c.G)) * ColorLevels + Level(c.B);
        static int Level(float v) => v > 0f ? (int)(MathF.Sqrt(MathF.Min(v, 1f)) * (ColorLevels - 1) + 0.5f) : 0; // NaN → 0
    }

    private static Color KeyColor(int key, byte alpha)
    {
        const int max = ColorLevels - 1;
        return Color.FromArgb(alpha, (byte)(key / (ColorLevels * ColorLevels) * 255 / max), (byte)(key / ColorLevels % ColorLevels * 255 / max), (byte)(key % ColorLevels * 255 / max));
    }

    private IBrush HaloBrush(int key) => _haloBrushes[key] ??= new ImmutableSolidColorBrush(KeyColor(key, 0x40));

    private static void DrawLine(DrawingContext context, in ViewProjection projection, IPen pen, Vector3 a, Vector3 b)
    {
        // ponytail: a line with an end behind the camera is dropped rather than clipped; clip to the near plane if it flickers when zoomed in.
        if (projection.Project(a, out var sa, out _) && projection.Project(b, out var sb, out _))
            context.DrawLine(pen, new Point(sa.X, sa.Y), new Point(sb.X, sb.Y));
    }

    /// <summary>The three bounding-box edges from its minimum corner, each labelled with its extent in the display unit.</summary>
    private void DrawAxes(DrawingContext context, in ViewProjection projection)
    {
        var size = _max - _min;
        for (int a = 0; a < 3; a++)
        {
            var end = _min + a switch { 0 => new Vector3(size.X, 0, 0), 1 => new Vector3(0, size.Y, 0), _ => new Vector3(0, 0, size.Z) };
            DrawLine(context, projection, AxisPens[a], _min, end);
            if (!projection.Project(end, out var s, out _)) continue;
            context.DrawText(_labels[a] ??= AxisLabel(a, a switch { 0 => size.X, 1 => size.Y, _ => size.Z }), new Point(s.X + 4, s.Y - 6));
        }
    }

    private FormattedText AxisLabel(int axis, float extent)
    {
        string text = DisplayUnit == CoordinateUnit.Percent ? $"{"XYZ"[axis]} 100 %" : string.Create(CultureInfo.CurrentCulture, $"{"XYZ"[axis]} {extent:0.00} m");
        return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11, LabelBrush);
    }

    private void DrawSlice(DrawingContext context, in ViewProjection projection, SlicePlane slice)
    {
        var pad = (_max - _min) * 0.05f + new Vector3(0.01f);
        Vector3 lo = _min - pad, hi = _max + pad;
        float p = slice.Position;
        Span<Vector3> corners = slice.Axis switch
        {
            SliceAxis.X => [new(p, lo.Y, lo.Z), new(p, hi.Y, lo.Z), new(p, hi.Y, hi.Z), new(p, lo.Y, hi.Z)],
            SliceAxis.Y => [new(lo.X, p, lo.Z), new(hi.X, p, lo.Z), new(hi.X, p, hi.Z), new(lo.X, p, hi.Z)],
            _ => [new(lo.X, lo.Y, p), new(hi.X, lo.Y, p), new(hi.X, hi.Y, p), new(lo.X, hi.Y, p)],
        };
        Span<Point> screen = stackalloc Point[4];
        for (int i = 0; i < 4; i++)
        {
            if (!projection.Project(corners[i], out var s, out _)) return;
            screen[i] = new Point(s.X, s.Y);
        }
        var geometry = new StreamGeometry(); // one small allocation per frame, only while a slice is shown
        using (var g = geometry.Open())
        {
            g.BeginFigure(screen[0], true);
            for (int i = 1; i < 4; i++) g.LineTo(screen[i]);
            g.EndFigure(true);
        }
        context.DrawGeometry(SliceBrush, SlicePen, geometry);
    }

    private void DrawFrustum(DrawingContext context, in ViewProjection projection, CameraFrustum f)
    {
        float length = _hasBounds ? MathF.Max(0.1f, (_max - _min).Length() * 0.12f) : 0.3f;
        var forward = Vector3.Normalize(f.Forward);
        var right = Vector3.Normalize(Vector3.Cross(forward, f.Up));
        var up = Vector3.Cross(right, forward);
        float halfHeight = MathF.Tan(f.VerticalFieldOfView / 2f) * length, halfWidth = halfHeight * f.Aspect;
        var center = f.Position + forward * length;
        Span<Vector3> corners =
        [
            center - right * halfWidth - up * halfHeight, center + right * halfWidth - up * halfHeight,
            center + right * halfWidth + up * halfHeight, center - right * halfWidth + up * halfHeight,
        ];
        for (int i = 0; i < 4; i++)
        {
            DrawLine(context, projection, FrustumPen, f.Position, corners[i]);
            DrawLine(context, projection, FrustumPen, corners[i], corners[(i + 1) % 4]);
        }
    }

    // ---- Input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var position = e.GetPosition(this);
        _pointers[e.Pointer.Id] = position;
        e.Pointer.Capture(this);
        if (_pointers.Count == 1)
        {
            var p = e.GetCurrentPoint(this).Properties;
            _pressPosition = position;
            _panning = p.IsRightButtonPressed || p.IsMiddleButtonPressed;
            _moved = false;
            _dragging = !_panning && DragCommand != null && SelectedIndex >= 0 && Positions is { } points &&
                        Camera.Projection((float)Bounds.Width, (float)Bounds.Height).HitTest(points, new Vector2((float)position.X, (float)position.Y),
                            (float)(e.Pointer.Type == PointerType.Mouse ? MouseHitRadius : TouchHitRadius)) == SelectedIndex;
        }
        else
        {
            _moved = true; // a second finger: never a tap
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_pointers.TryGetValue(e.Pointer.Id, out var last)) return;
        var position = e.GetPosition(this);
        float height = (float)Bounds.Height;
        var camera = Camera;
        if (_pointers.Count == 1)
        {
            if (!_moved && Math.Abs(position.X - _pressPosition.X) < TapSlop && Math.Abs(position.Y - _pressPosition.Y) < TapSlop) return;
            bool wasMoved = _moved;
            _moved = true;
            float dx = (float)(position.X - last.X), dy = (float)(position.Y - last.Y);
            if (_dragging && Positions is { } points && SelectedIndex >= 0 && SelectedIndex < points.Count)
            {
                var projection = camera.Projection((float)Bounds.Width, height);
                if (projection.Project(points[SelectedIndex], out _, out float depth))
                    DragCommand?.Execute(new PointDrag((projection.Right * dx - projection.Up * dy) * (depth / projection.FocalLength), !wasMoved));
                _pointers[e.Pointer.Id] = position;
                e.Handled = true;
                return;
            }
            camera = _panning ? camera.Pan(dx, dy, height) : camera.Orbit(-dx * OrbitRadiansPerPixel, dy * OrbitRadiansPerPixel);
        }
        else if (_pointers.Count == 2)
        {
            var other = last;
            foreach (var (id, p) in _pointers)
                if (id != e.Pointer.Id) other = p;
            var pan = (position - last) / 2; // movement of the midpoint
            double before = Distance(last, other), after = Distance(position, other);
            camera = camera.Pan((float)pan.X, (float)pan.Y, height);
            if (before > 1 && after > 1) camera = camera.Zoom((float)(before / after));
        }
        _pointers[e.Pointer.Id] = position;
        SetCurrentValue(CameraProperty, camera);
        e.Handled = true;

        static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pointers.Remove(e.Pointer.Id)) return;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (_pointers.Count > 0 || _moved || _panning) return;

        var position = e.GetPosition(this);
        int index = -1;
        if (Positions is { } points)
            index = Camera.Projection((float)Bounds.Width, (float)Bounds.Height).HitTest(points,
                new Vector2((float)position.X, (float)position.Y), (float)(e.Pointer.Type == PointerType.Mouse ? MouseHitRadius : TouchHitRadius));
        SetCurrentValue(SelectedIndexProperty, index);
        PointTapped?.Invoke(this, index);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pointers.Remove(e.Pointer.Id);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        SetCurrentValue(CameraProperty, Camera.Zoom(MathF.Pow(0.85f, (float)e.Delta.Y)));
        e.Handled = true;
    }
}

using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using LightShow.App.Pages;
using LightShow.Effects;

namespace LightShow.App.Controls;

/// <summary>A parameter's keys as diamonds on the curve of its value from the clip's start to its end (half a diamond in from
/// either edge; the lowest key at the bottom, the highest at the top). A press selects the key under the pointer, a drag moves it in time, and a press beside the keys adds one there.</summary>
public sealed class KeyStrip : Control
{
    public static readonly StyledProperty<IList<KeyframeViewModel>?> KeysProperty =
        AvaloniaProperty.Register<KeyStrip, IList<KeyframeViewModel>?>(nameof(Keys));
    /// <summary>Seconds the strip stands for: the clip's length. Keys after it widen the strip.</summary>
    public static readonly StyledProperty<double> SpanProperty = AvaloniaProperty.Register<KeyStrip, double>(nameof(Span));
    public static readonly StyledProperty<KeyframeViewModel?> SelectedKeyProperty =
        AvaloniaProperty.Register<KeyStrip, KeyframeViewModel?>(nameof(SelectedKey), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Gets the time (seconds) a press beside the keys asks for a new key at.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> AddCommandProperty =
        AvaloniaProperty.Register<KeyStrip, System.Windows.Input.ICommand?>(nameof(AddCommand));
    /// <summary>Runs when a key was let go after a drag.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> MovedCommandProperty =
        AvaloniaProperty.Register<KeyStrip, System.Windows.Input.ICommand?>(nameof(MovedCommand));

    private static Cursor? _move;
    private KeyframeViewModel? _dragged;
    private double _pressed, _grab, _scale; // where the press was; from there to the key; the seconds the strip stands for
    private bool _moved;

    private static readonly IBrush Track = new SolidColorBrush(Colors.Gray, 0.25);
    private readonly List<KeyframeViewModel> _watched = [];
    private bool _attached;

    static KeyStrip() => AffectsRender<KeyStrip>(KeysProperty, SpanProperty, SelectedKeyProperty);

    public IList<KeyframeViewModel>? Keys { get => GetValue(KeysProperty); set => SetValue(KeysProperty, value); }
    public double Span { get => GetValue(SpanProperty); set => SetValue(SpanProperty, value); }
    public KeyframeViewModel? SelectedKey { get => GetValue(SelectedKeyProperty); set => SetValue(SelectedKeyProperty, value); }

    public System.Windows.Input.ICommand? AddCommand { get => GetValue(AddCommandProperty); set => SetValue(AddCommandProperty, value); }
    public System.Windows.Input.ICommand? MovedCommand { get => GetValue(MovedCommandProperty); set => SetValue(MovedCommandProperty, value); }

    /// <summary>The key drawn nearest to <paramref name="x"/> and within <paramref name="tolerance"/> pixels of it; -1 for none.
    /// The strip is as long as the latest of: <paramref name="span"/>, the last key, one second.</summary>
    public static int KeyAt(IReadOnlyList<double> times, double span, double width, double x, double tolerance = 6)
    {
        double seconds = Seconds(times, span);
        int best = -1;
        for (int i = 0; i < times.Count; i++)
            if (Math.Abs(times[i] / seconds * width - x) is var off && off <= tolerance && (best < 0 || off < Math.Abs(times[best] / seconds * width - x)))
                best = i;
        return best;
    }

    /// <summary>Half the width of a diamond.</summary>
    private double Radius => Math.Min(Bounds.Height / 2, 6);

    private static double Seconds(IReadOnlyList<double> times, double span) => Math.Max(Math.Max(span, 1), times.Count == 0 ? 0 : times.Max());

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != KeysProperty || !_attached) return;
        Watch(change.OldValue as INotifyCollectionChanged, false);
        Watch(Keys as INotifyCollectionChanged, true);
    }

    // The keys outlive the strip: it listens to them only while it is on screen.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Watch(Keys as INotifyCollectionChanged, true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Watch(Keys as INotifyCollectionChanged, false);
    }

    private void OnKeysChanged(object? sender, NotifyCollectionChangedEventArgs e) => Watch(null, true);

    /// <summary>Follows the list and the times of the keys there are now, or stops following.</summary>
    private void Watch(INotifyCollectionChanged? list, bool on)
    {
        if (list != null && on) list.CollectionChanged += OnKeysChanged;
        else if (list != null) list.CollectionChanged -= OnKeysChanged;
        foreach (var key in _watched) key.PropertyChanged -= OnKeyChanged;
        _watched.Clear();
        if (on) _watched.AddRange(Keys ?? []);
        foreach (var key in _watched) key.PropertyChanged += OnKeyChanged;
        InvalidateVisual();
    }

    private void OnKeyChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Keys is not { } keys) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        double x = e.GetPosition(this).X;
        _scale = Seconds([.. keys.Select(k => k.Time)], Span);
        int at = At(x);
        if (at < 0)
        {
            double time = TimeAt(x);
            if (AddCommand?.CanExecute(time) != true) return;
            AddCommand.Execute(time);
            at = At(x);
            if (at < 0) return;
        }
        SelectedKey = _dragged = keys[at];
        (_pressed, _grab, _moved) = (x, Radius + _dragged.Time / _scale * (Bounds.Width - 2 * Radius) - x, false);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private int At(double x) => KeyAt([.. (Keys ?? []).Select(k => k.Time)], Span, Bounds.Width - 2 * Radius, x - Radius);

    /// <summary>The time under that pixel, to a hundredth of a second and inside the strip.</summary>
    private double TimeAt(double x) => Math.Clamp(Math.Round((x - Radius) / Math.Max(1, Bounds.Width - 2 * Radius) * _scale, 2), 0, _scale);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double x = e.GetPosition(this).X;
        if (_dragged == null)
        {
            Cursor = At(x) >= 0 ? _move ??= new Cursor(StandardCursorType.SizeWestEast) : Cursor.Default;
            return;
        }
        _moved |= Math.Abs(x - _pressed) > 2; // a click leaves the key's time as it is
        if (_moved) _dragged.Time = TimeAt(x + _grab);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragged == null) return;
        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void EndDrag()
    {
        bool moved = _dragged != null && _moved;
        _dragged = null;
        if (moved) MovedCommand?.Execute(null);
        InvalidateVisual();
    }

    /// <summary>Where a value is between the lowest and the highest key; in the middle if all are the same.</summary>
    private double Y(double value, double low, double high) =>
        double.IsFinite(value) && high > low ? Radius + (high - value) / (high - low) * (Bounds.Height - 2 * Radius) : Bounds.Height / 2;

    /// <summary>The value over time, a point per pixel, as the effect plays it.</summary>
    internal IReadOnlyList<Point> Curve(double seconds)
    {
        var played = new KeyframeParam([.. (Keys ?? []).Select(k => new Keyframe(k.Time, (float)k.Value, k.Easing))]);
        if (played.Keys.Count == 0) return [];
        var context = new EffectContext { Geometry = null! };
        double w = Bounds.Width - 2 * Radius, low = played.Keys.Min(k => k.Value), high = played.Keys.Max(k => k.Value);
        return [.. Enumerable.Range(0, Math.Max(0, (int)w) + 1).Select(i => new Point(Radius + i, Y(played.Eval(context, i / Math.Max(1, w) * seconds), low, high)))];
    }

    public override void Render(DrawingContext context)
    {
        // The line starts and ends half a diamond inside, so the first and the last key are whole and can be pressed.
        double r = Radius, w = Bounds.Width - 2 * r;
        context.DrawRectangle(Track, null, new Rect(Bounds.Size), 3, 3); // also what a press lands on
        if (Keys is not { Count: > 0 } keys) return;
        var accent = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? found) && found is Color c ? c : Colors.DodgerBlue;
        IBrush fill = new SolidColorBrush(accent);
        var selected = new Pen(this.TryFindResource("SystemControlForegroundBaseHighBrush", ActualThemeVariant, out found) && found is IBrush b ? b : Brushes.White, 2);
        double seconds = _dragged != null ? _scale : Seconds([.. keys.Select(k => k.Time)], Span); // a drag does not stretch the strip
        context.DrawGeometry(null, new Pen(fill, 1.5), new PolylineGeometry(Curve(seconds), false));
        double low = keys.Min(k => k.Value), high = keys.Max(k => k.Value);
        foreach (var key in keys)
        {
            double x = r + key.Time / seconds * w, mid = Y(key.Value, low, high);
            var diamond = new PolylineGeometry([new Point(x, mid - r), new Point(x + r, mid), new Point(x, mid + r), new Point(x - r, mid)], true);
            context.DrawGeometry(fill, ReferenceEquals(key, SelectedKey) ? selected : null, diamond);
        }
    }
}

using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using LightShow.App.Pages;

namespace LightShow.App.Controls;

/// <summary>A parameter's keys as diamonds on a line from the clip's start to its end (half a diamond in from either
/// edge). A press selects the key under the pointer.</summary>
public sealed class KeyStrip : Control
{
    public static readonly StyledProperty<IList<KeyframeViewModel>?> KeysProperty =
        AvaloniaProperty.Register<KeyStrip, IList<KeyframeViewModel>?>(nameof(Keys));
    /// <summary>Seconds the strip stands for: the clip's length. Keys after it widen the strip.</summary>
    public static readonly StyledProperty<double> SpanProperty = AvaloniaProperty.Register<KeyStrip, double>(nameof(Span));
    public static readonly StyledProperty<KeyframeViewModel?> SelectedKeyProperty =
        AvaloniaProperty.Register<KeyStrip, KeyframeViewModel?>(nameof(SelectedKey), defaultBindingMode: BindingMode.TwoWay);

    private static readonly IBrush Track = new SolidColorBrush(Colors.Gray, 0.25);
    private readonly List<KeyframeViewModel> _watched = [];
    private bool _attached;

    static KeyStrip() => AffectsRender<KeyStrip>(KeysProperty, SpanProperty, SelectedKeyProperty);

    public IList<KeyframeViewModel>? Keys { get => GetValue(KeysProperty); set => SetValue(KeysProperty, value); }
    public double Span { get => GetValue(SpanProperty); set => SetValue(SpanProperty, value); }
    public KeyframeViewModel? SelectedKey { get => GetValue(SelectedKeyProperty); set => SetValue(SelectedKeyProperty, value); }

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
        int at = KeyAt([.. keys.Select(k => k.Time)], Span, Bounds.Width - 2 * Radius, e.GetPosition(this).X - Radius);
        if (at < 0) return;
        SelectedKey = keys[at];
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        // The line starts and ends half a diamond inside, so the first and the last key are whole and can be pressed.
        double r = Radius, w = Bounds.Width - 2 * r, mid = Bounds.Height / 2;
        context.DrawRectangle(Track, null, new Rect(Bounds.Size), 3, 3); // also what a press lands on
        if (Keys is not { Count: > 0 } keys) return;
        var accent = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? found) && found is Color c ? c : Colors.DodgerBlue;
        IBrush fill = new SolidColorBrush(accent);
        var selected = new Pen(this.TryFindResource("SystemControlForegroundBaseHighBrush", ActualThemeVariant, out found) && found is IBrush b ? b : Brushes.White, 2);
        double seconds = Seconds([.. keys.Select(k => k.Time)], Span);
        foreach (var key in keys)
        {
            double x = r + key.Time / seconds * w;
            var diamond = new PolylineGeometry([new Point(x, mid - r), new Point(x + r, mid), new Point(x, mid + r), new Point(x - r, mid)], true);
            context.DrawGeometry(fill, ReferenceEquals(key, SelectedKey) ? selected : null, diamond);
        }
    }
}

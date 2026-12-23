using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace LightShow.App.Controls;

/// <summary>A song's waveform with beat markers and the playhead. A click or drag asks <see cref="SeekCommand"/>
/// for that time in seconds.</summary>
public class WaveformView : Control
{
    public static readonly StyledProperty<float[]?> PeaksProperty = AvaloniaProperty.Register<WaveformView, float[]?>(nameof(Peaks));
    public static readonly StyledProperty<double[]?> BeatsProperty = AvaloniaProperty.Register<WaveformView, double[]?>(nameof(Beats));
    public static readonly StyledProperty<double> DurationProperty = AvaloniaProperty.Register<WaveformView, double>(nameof(Duration));
    public static readonly StyledProperty<double> PositionProperty = AvaloniaProperty.Register<WaveformView, double>(nameof(Position));
    public static readonly StyledProperty<ICommand?> SeekCommandProperty = AvaloniaProperty.Register<WaveformView, ICommand?>(nameof(SeekCommand));

    private static readonly IBrush Background = new ImmutableSolidColorBrush(Color.FromRgb(16, 18, 24));
    private static readonly IPen Wave = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(70, 160, 230)));
    private static readonly IPen Beat = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(150, 255, 190, 60)));
    private static readonly IPen Playhead = new ImmutablePen(Brushes.White, 2);

    static WaveformView() => AffectsRender<WaveformView>(PeaksProperty, BeatsProperty, DurationProperty, PositionProperty);

    /// <summary>Peak sample value 0..1 at even steps over the song (<see cref="LightShow.Effects.MusicAnalysis.WaveformPeaks"/>).</summary>
    public float[]? Peaks { get => GetValue(PeaksProperty); set => SetValue(PeaksProperty, value); }
    /// <summary>Beat times in seconds.</summary>
    public double[]? Beats { get => GetValue(BeatsProperty); set => SetValue(BeatsProperty, value); }
    /// <summary>Length of the song in seconds.</summary>
    public double Duration { get => GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    /// <summary>Where the playhead is, in seconds.</summary>
    public double Position { get => GetValue(PositionProperty); set => SetValue(PositionProperty, value); }
    public ICommand? SeekCommand { get => GetValue(SeekCommandProperty); set => SetValue(SeekCommandProperty, value); }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height, mid = h / 2;
        context.FillRectangle(Background, new Rect(0, 0, w, h)); // also what makes the whole area take clicks
        if (!(Duration > 0) || w < 1) return;

        if (Peaks is { Length: > 0 } peaks)
            for (int x = 0; x < (int)w; x++)
            {
                // The loudest peak under this pixel column.
                int from = (int)(x / w * peaks.Length), to = Math.Max(from + 1, (int)((x + 1) / w * peaks.Length));
                float peak = 0;
                for (int i = from; i < to && i < peaks.Length; i++) peak = Math.Max(peak, peaks[i]);
                double half = Math.Max(0.5, peak * (mid - 2));
                context.DrawLine(Wave, new Point(x + 0.5, mid - half), new Point(x + 0.5, mid + half));
            }

        if (Beats is { } beats && beats.Length < w) // closer than a pixel apart they would only be a band
            foreach (double beat in beats)
            {
                double x = Math.Round(beat / Duration * w) + 0.5;
                context.DrawLine(Beat, new Point(x, 0), new Point(x, h));
            }

        double head = Math.Clamp(Position / Duration, 0, 1) * w;
        context.DrawLine(Playhead, new Point(head, 0), new Point(head, h));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        e.Pointer.Capture(this);
        Seek(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (ReferenceEquals(e.Pointer.Captured, this)) Seek(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
    }

    private void Seek(PointerEventArgs e)
    {
        if (!(Duration > 0) || Bounds.Width < 1) return;
        object seconds = Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1) * Duration;
        if (SeekCommand?.CanExecute(seconds) == true) SeekCommand.Execute(seconds);
    }
}

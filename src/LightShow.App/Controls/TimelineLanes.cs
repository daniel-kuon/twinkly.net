using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using LightShow.App.Pages;

namespace LightShow.App.Controls;

/// <summary>The drawing surface of the timeline editor: the music's waveform and beats on top, below it one row per
/// track with its clips, and the playhead. Only draws and passes the pointer on; what a drag does (snapping, limits)
/// is decided by the <see cref="TimelineViewModel"/>.
/// <para>Top band: click or drag moves the playhead. Clip: click selects (Ctrl adds), drag moves it (also to another
/// row), dragging an edge resizes. Wheel scrolls in time, Ctrl+wheel zooms, the tilt wheel moves the playhead. A drag with the right button draws the loop
/// selection, a right click clears it. An effect dragged in from the effect list becomes a clip where it is dropped.</para></summary>
public class TimelineLanes : Control
{
    public static readonly StyledProperty<TimelineViewModel?> TimelineProperty =
        AvaloniaProperty.Register<TimelineLanes, TimelineViewModel?>(nameof(Timeline));

    private const double Header = 56, Row = 40, Edge = 6;
    private static readonly IBrush Back = new ImmutableSolidColorBrush(Color.FromRgb(16, 18, 24));
    private static readonly IBrush RowA = new ImmutableSolidColorBrush(Color.FromRgb(26, 29, 38));
    private static readonly IBrush RowB = new ImmutableSolidColorBrush(Color.FromRgb(32, 36, 46));
    private static readonly IBrush RowSelected = new ImmutableSolidColorBrush(Color.FromRgb(44, 52, 70));
    private static readonly IBrush Beyond = new ImmutableSolidColorBrush(Color.FromArgb(140, 0, 0, 0));
    private static readonly IBrush ClipFill = new ImmutableSolidColorBrush(Color.FromRgb(52, 120, 180));
    private static readonly IBrush CopyFill = new ImmutableSolidColorBrush(Color.FromRgb(150, 90, 170));
    private static readonly IBrush Text = new ImmutableSolidColorBrush(Color.FromRgb(230, 230, 235));
    private static readonly IBrush Faint = new ImmutableSolidColorBrush(Color.FromArgb(150, 230, 230, 235));
    private static readonly IPen Wave = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(70, 160, 230)));
    private static readonly IPen Beat = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(90, 255, 190, 60)));
    private static readonly IPen Fade = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(200, 255, 255, 255)));
    private static readonly IPen SelectedPen = new ImmutablePen(Brushes.White, 2);
    private static readonly IPen Playhead = new ImmutablePen(Brushes.White, 2);
    private static readonly IBrush LoopFill = new ImmutableSolidColorBrush(Color.FromArgb(50, 255, 210, 80));
    private static readonly IPen LoopEdge = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(220, 255, 210, 80)));
    private static readonly Cursor Resize = new(StandardCursorType.SizeWestEast);
    private static readonly double[] TickSteps = [0.1, 0.5, 1, 2, 5, 10, 30, 60, 300];

    private enum Drag { None, Seek, Move, Left, Right, Loop }

    private double _offset; // seconds at the left edge
    private Drag _drag;
    private ClipViewModel? _clip;
    private double _grab;   // seconds from the dragged clip's start to where it was taken
    private Point _pressed; // where the right button went down
    private bool _drawing;  // the right button has moved far enough to count as a drag
    private double _tilt;   // parts of a tilt-wheel notch not yet stepped (trackpads send fractions)

    static TimelineLanes()
    {
        ClipToBoundsProperty.OverrideDefaultValue<TimelineLanes>(true);
        FocusableProperty.OverrideDefaultValue<TimelineLanes>(true); // so Ctrl+Z reaches the screen after a click here
        DragDrop.AllowDropProperty.OverrideDefaultValue<TimelineLanes>(true);
        DragDrop.DragOverEvent.AddClassHandler<TimelineLanes>((lanes, e) =>
        {
            e.DragEffects = lanes.Timeline != null && e.DataTransfer.Contains(EffectLibraryViewModel.DragFormat) && e.GetPosition(lanes).Y >= Header
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        DragDrop.DropEvent.AddClassHandler<TimelineLanes>((lanes, e) =>
        {
            var p = e.GetPosition(lanes);
            if (lanes.Timeline is not { } vm || p.Y < Header || e.DataTransfer.TryGetValue(EffectLibraryViewModel.DragFormat) is not { } effect) return;
            vm.DropEffect(effect, lanes.TimeAt(p), (int)((p.Y - Header) / Row));
            lanes.Focus(); // so Ctrl+Z takes the new clip back
            e.Handled = true;
        });
        TimelineProperty.Changed.AddClassHandler<TimelineLanes>((lanes, e) =>
        {
            if (e.OldValue is TimelineViewModel old)
            {
                old.Changed -= lanes.Redraw;
                old.PropertyChanged -= lanes.OnViewModelChanged;
            }
            if (e.NewValue is TimelineViewModel now)
            {
                now.Changed += lanes.Redraw;
                now.PropertyChanged += lanes.OnViewModelChanged;
            }
            lanes.Redraw();
        });
    }

    public TimelineViewModel? Timeline { get => GetValue(TimelineProperty); set => SetValue(TimelineProperty, value); }

    private void Redraw()
    {
        InvalidateMeasure(); // the number of rows may have changed
        InvalidateVisual();
    }

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TimelineViewModel.Position) && Timeline is { IsPlaying: true } vm) KeepInView(vm);
        InvalidateVisual();
    }

    /// <summary>Scrolls so that the playhead shows, if it has moved out of view.</summary>
    private void KeepInView(TimelineViewModel vm)
    {
        if (!(Bounds.Width > 0)) return;
        double x = (vm.Position - _offset) * vm.Zoom;
        if (x < 0 || x > Bounds.Width) _offset = Math.Max(0, vm.Position - 20 / vm.Zoom);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 600, Header + Math.Max(1, Timeline?.Tracks.Count ?? 0) * Row);

    private static FormattedText Label(string text, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11, brush);

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        context.FillRectangle(Back, new Rect(0, 0, w, h)); // also what makes the whole area take clicks
        if (Timeline is not { Current: not null } vm || w < 1) return;
        double pps = Math.Max(vm.Zoom, 1);
        double X(double t) => (t - _offset) * pps;

        for (int row = 0; row < vm.Tracks.Count; row++)
        {
            var band = new Rect(0, Header + row * Row, w, Row);
            context.FillRectangle(vm.Tracks[row] == vm.SelectedTrack ? RowSelected : row % 2 == 0 ? RowA : RowB, band);
        }

        if (vm.Music is { } music)
        {
            if (music.WaveformPeaks is { Length: > 0 } peaks && music.Duration > 0)
            {
                double perSecond = peaks.Length / music.Duration, mid = Header / 2;
                for (int x = 0; x < (int)w; x++)
                {
                    // The loudest peak under this pixel column.
                    int from = (int)((_offset + x / pps) * perSecond), to = Math.Max(from + 1, (int)((_offset + (x + 1) / pps) * perSecond));
                    if (from >= peaks.Length) break;
                    float peak = 0;
                    for (int i = Math.Max(from, 0); i < to && i < peaks.Length; i++) peak = Math.Max(peak, peaks[i]);
                    double half = Math.Max(0.5, peak * (mid - 2));
                    context.DrawLine(Wave, new Point(x + 0.5, mid - half), new Point(x + 0.5, mid + half));
                }
            }
            var beats = music.BeatsBetween(_offset - 1e-9, _offset + w / pps);
            if (beats.Count * 4 < w) // closer than a few pixels apart they would only be a band
                foreach (double beat in beats)
                {
                    double x = Math.Round(X(beat)) + 0.5;
                    context.DrawLine(Beat, new Point(x, 0), new Point(x, h));
                }
        }

        // Seconds along the top, at steps that leave room for the numbers.
        double step = TickSteps.FirstOrDefault(s => s * pps >= 60, 600);
        for (double t = Math.Ceiling(_offset / step) * step; X(t) < w; t += step)
            context.DrawText(Label(t.ToString(step < 1 ? "0.0" : "0", CultureInfo.CurrentCulture), Faint), new Point(X(t) + 3, 2));

        for (int row = 0; row < vm.Tracks.Count; row++)
            context.DrawText(Label(vm.Tracks[row].Name, Faint), new Point(4, Header + row * Row + Row - 15));

        foreach (var clip in vm.Clips)
        {
            var box = BoxOf(clip, pps);
            if (box.Right < 0 || box.X > w) continue;
            context.DrawRectangle(clip.IsGroupCopy ? CopyFill : ClipFill, clip.IsSelected ? SelectedPen : null, box, 4, 4);
            // The fades as ramps.
            double fadeIn = Math.Min(clip.FadeIn, clip.Duration) * pps, fadeOut = Math.Min(clip.FadeOut, clip.Duration) * pps;
            if (fadeIn > 1) context.DrawLine(Fade, box.BottomLeft, new Point(box.X + fadeIn, box.Y));
            if (fadeOut > 1) context.DrawLine(Fade, new Point(box.Right - fadeOut, box.Y), box.BottomRight);
            using (context.PushClip(box))
                context.DrawText(Label(clip.Title, Text), new Point(Math.Max(box.X, 0) + 5, box.Y + 3));
        }

        if (vm.LoopRange is { } loop)
        {
            double from = Math.Round(X(loop.From)) + 0.5, to = Math.Round(X(loop.To)) + 0.5;
            context.FillRectangle(LoopFill, new Rect(from, 0, to - from, h));
            context.DrawLine(LoopEdge, new Point(from, 0), new Point(from, h));
            context.DrawLine(LoopEdge, new Point(to, 0), new Point(to, h));
        }

        if (X(vm.Length) < w) context.FillRectangle(Beyond, new Rect(Math.Max(0, X(vm.Length)), 0, w, h));
        double head = X(vm.Position);
        context.DrawLine(Playhead, new Point(head, 0), new Point(head, h));
    }

    private Rect BoxOf(ClipViewModel clip, double pps) =>
        new((clip.Start - _offset) * pps, Header + clip.TrackIndex * Row + 3, Math.Max(clip.Duration * pps, 2), Row - 18);

    /// <summary>The clip under the point and which part of it: an edge (within a few pixels) or its body.</summary>
    private (ClipViewModel? Clip, Drag Part) Hit(Point p)
    {
        if (Timeline is not { } vm) return (null, Drag.None);
        double pps = Math.Max(vm.Zoom, 1);
        foreach (var clip in vm.Clips.Reverse()) // the one drawn last is on top
        {
            var box = BoxOf(clip, pps);
            if (p.Y < Header + clip.TrackIndex * Row || p.Y >= Header + (clip.TrackIndex + 1) * Row || p.X < box.X - Edge / 2 || p.X > box.Right + Edge / 2) continue;
            // A clip too narrow for two edges and a body is all body, except its end.
            if (p.X >= box.Right - Edge) return (clip, Drag.Right);
            return (clip, p.X <= box.X + Edge && box.Width > 3 * Edge ? Drag.Left : Drag.Move);
        }
        return (null, Drag.None);
    }

    private double TimeAt(Point p) => _offset + p.X / Math.Max(Timeline?.Zoom ?? 1, 1);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Timeline is not { } vm) return;
        var p = e.GetPosition(this);
        e.Pointer.Capture(this);
        Focus();
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            (_drag, _pressed, _drawing) = (Drag.Loop, p, false);
            return;
        }
        if (p.Y < Header)
        {
            _drag = Drag.Seek;
            vm.SeekCommand.Execute(TimeAt(p));
            return;
        }
        var (clip, part) = Hit(p);
        if (clip == null)
        {
            _drag = Drag.None;
            vm.SelectTrack((int)((p.Y - Header) / Row));
            return;
        }
        bool add = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (e.ClickCount == 2 && !add && clip.IsGroupCopy)
        {
            _drag = Drag.None; // the lanes show something else now
            vm.OpenGroup(clip);
            return;
        }
        if (add || !clip.IsSelected) vm.Select(clip, add); // pressing a selected clip keeps the selection, to drag it
        (_drag, _clip, _grab) = (add ? Drag.None : part, clip, TimeAt(p) - clip.Start);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (Timeline is not { } vm || !ReferenceEquals(e.Pointer.Captured, this))
        {
            Cursor = Hit(p).Part is Drag.Left or Drag.Right ? Resize : Cursor.Default;
            return;
        }
        switch (_drag)
        {
            case Drag.Seek: vm.SeekCommand.Execute(TimeAt(p)); break;
            case Drag.Move: vm.MoveClip(_clip!, TimeAt(p) - _grab, (int)Math.Floor((p.Y - Header) / Row)); break;
            case Drag.Left or Drag.Right: vm.ResizeClip(_clip!, _drag == Drag.Left, TimeAt(p)); break;
            case Drag.Loop:
                _drawing |= Math.Abs(p.X - _pressed.X) > 3;
                if (_drawing) vm.SetLoopRange(TimeAt(_pressed), TimeAt(p));
                break;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
        if (_drag == Drag.Loop && !_drawing) Timeline?.ClearLoopRange(); // a right click
        _drag = Drag.None;
        Timeline?.EndDrag(); // the next drag is an undo step of its own
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Timeline is not { } vm) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Zoom around the pointer: the time under it stays under it.
            var p = e.GetPosition(this);
            double t = TimeAt(p);
            vm.Zoom = Math.Clamp(vm.Zoom * Math.Pow(1.25, e.Delta.Y), 5, 800);
            _offset = Math.Max(0, t - p.X / vm.Zoom);
        }
        else if (Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y)) // mostly sideways; a diagonal trackpad swipe that is mostly vertical scrolls
        {
            // The tilt wheel moves the playhead, one step per whole notch; tilted right (a negative X here) is forwards.
            _tilt -= e.Delta.X;
            double whole = Math.Truncate(_tilt);
            if (whole != 0)
            {
                _tilt -= whole;
                vm.StepPlayhead(whole);
                KeepInView(vm);
            }
        }
        else _offset = Math.Max(0, _offset - e.Delta.Y * 80 / Math.Max(vm.Zoom, 1));
        e.Handled = true;
        InvalidateVisual();
    }
}

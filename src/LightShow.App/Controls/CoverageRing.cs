using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace LightShow.App.Controls;

/// <summary>The circle around the tree seen from above: one arc per sector, green where a camera stop covers it, and a
/// dot where each stop stands.</summary>
public class CoverageRing : Control
{
    public static readonly StyledProperty<IReadOnlyList<bool>?> SectorsProperty =
        AvaloniaProperty.Register<CoverageRing, IReadOnlyList<bool>?>(nameof(Sectors));
    public static readonly StyledProperty<IReadOnlyList<double>?> StopAnglesProperty =
        AvaloniaProperty.Register<CoverageRing, IReadOnlyList<double>?>(nameof(StopAngles));

    private static readonly IPen Covered = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x33, 0xFF, 0x4D)), 6);
    private static readonly IPen Open = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)), 6);
    private static readonly IBrush Dot = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));

    static CoverageRing() => AffectsRender<CoverageRing>(SectorsProperty, StopAnglesProperty);

    /// <summary>Equal sectors of the circle, the first starting at 0°.</summary>
    public IReadOnlyList<bool>? Sectors { get => GetValue(SectorsProperty); set => SetValue(SectorsProperty, value); }
    /// <summary>Degrees, same zero and direction as the sectors.</summary>
    public IReadOnlyList<double>? StopAngles { get => GetValue(StopAnglesProperty); set => SetValue(StopAnglesProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Sectors is not { Count: > 0 } sectors) return;
        var center = Bounds.Center - Bounds.Position;
        double radius = Math.Min(Bounds.Width, Bounds.Height) / 2 - 8;
        if (radius <= 0) return;
        Point At(double degrees, double r) => center + new Vector(Math.Cos(degrees * Math.PI / 180), Math.Sin(degrees * Math.PI / 180)) * r;

        double step = 360.0 / sectors.Count;
        for (int i = 0; i < sectors.Count; i++)
        {
            var arc = new StreamGeometry();
            using (var g = arc.Open())
            {
                g.BeginFigure(At(i * step + 1, radius), false);
                g.ArcTo(At((i + 1) * step - 1, radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, sectors[i] ? Covered : Open, arc);
        }
        foreach (double angle in StopAngles ?? []) context.DrawEllipse(Dot, null, At(angle, radius), 5, 5);
    }
}

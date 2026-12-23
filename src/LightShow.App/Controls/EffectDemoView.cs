using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Controls;

/// <summary>A small live picture of an effect: it is rendered, as it would be for real lights, on a made-up sheet of
/// <see cref="Columns"/> × <see cref="Rows"/> LEDs and drawn as a filled rectangle. Modifiers are shown working on a
/// simple effect below them, music effects on a steady made-up beat.
/// <para>All demos share one timer of <see cref="FramesPerSecond"/>, which runs only while at least one is on screen;
/// a demo that is not in the window or not visible renders nothing.</para></summary>
public class EffectDemoView : Control
{
    public const int Columns = 16, Rows = 10;
    public const double FramesPerSecond = 15;

    public static readonly StyledProperty<EffectInfo?> InfoProperty = AvaloniaProperty.Register<EffectDemoView, EffectInfo?>(nameof(Info));
    public static readonly StyledProperty<Show?> ShowProperty = AvaloniaProperty.Register<EffectDemoView, Show?>(nameof(Show));

    private static readonly IBrush Back = new ImmutableSolidColorBrush(Color.FromRgb(16, 18, 24));
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly List<EffectDemoView> Live = [];
    private static DispatcherTimer? _timer;
    private static LedGeometry? _geometry;

    private readonly Rgb[] _frame = new Rgb[Columns * Rows];
    private ShowRenderer? _renderer;
    private Scene? _scene;

    static EffectDemoView()
    {
        AffectsRender<EffectDemoView>(InfoProperty, ShowProperty);
        InfoProperty.Changed.AddClassHandler<EffectDemoView>((demo, _) => demo._scene = null);
        ShowProperty.Changed.AddClassHandler<EffectDemoView>((demo, _) => demo._scene = null);
    }

    public EffectInfo? Info { get => GetValue(InfoProperty); set => SetValue(InfoProperty, value); }
    /// <summary>The show the effect is rendered against: a designed effect draws the layers its show has for it. Null: an empty show.</summary>
    public Show? Show { get => GetValue(ShowProperty); set => SetValue(ShowProperty, value); }

    /// <summary>The sheet the demos play on: bent into half a circle, 2 m high, so that position, height and the angle
    /// around the vertical axis all change across the picture. LEDs are numbered row by row from the bottom left.</summary>
    public static LedGeometry Geometry => _geometry ??= Build();

    private static LedGeometry Build()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("demo", "virtual", "demo", "Demo", Columns * Rows, ColorFormat.Rgb)]);
        for (int i = 0; i < inst.Leds.Count; i++)
        {
            float around = MathF.PI * (1f - (i % Columns + 0.5f) / Columns); // left to right
            inst.Leds[i].Position = new Vector3(0.6f * MathF.Cos(around), 2f * (i / Columns + 0.5f) / Rows, 0.6f * MathF.Sin(around));
        }
        return LedGeometry.From(inst);
    }

    /// <summary>The music the demos hear at <paramref name="t"/> seconds: two beats a second.</summary>
    public static MusicFrame MusicAt(double t)
    {
        double sinceBeat = t * 2 - Math.Floor(t * 2);
        float pulse = (float)Math.Exp(-5 * sinceBeat);
        return new MusicFrame(pulse, 0.5f + 0.4f * MathF.Sin((float)t * 3f), 0.5f + 0.4f * MathF.Sin((float)t * 7f), 0.25f + 0.7f * pulse, pulse,
            sinceBeat < 2 / FramesPerSecond, false);
    }

    /// <summary>A fresh copy of the effect alone as a scene, for the demos and the preview from the effect list.</summary>
    public static Scene DemoScene(EffectInfo info)
    {
        var effect = info.Create();
        // A modifier changes what is below it: gravity needs a ball to drop (gone for a moment every 3 s, so it drops again), particles need something that lights up here and there, the rest something that moves.
        LightShow.Effects.Effect? below = effect is Fall ? DroppedBall() : effect is ParticleModifier ? new Sparkle() : effect is Modifier ? new Chase() : null;
        return new Scene { Layers = below == null ? [new Layer { Content = effect }] : [new Layer { Content = below }, new Layer { Content = effect }] };

        static Balls DroppedBall()
        {
            var ball = new Balls();
            (ball.Params["1.y"], ball.Params["1.brightness"]) = (new ConstantParam(0.75f), new ExpressionParam("step(0.03, frac(t / 3))"));
            return ball;
        }
    }

    /// <summary>The colors of the sheet <paramref name="t"/> seconds into the demo, one per LED of <see cref="Geometry"/>.</summary>
    public ReadOnlySpan<Rgb> RenderFrame(double t)
    {
        if (Info is not { } info) return default;
        if (_scene == null)
        {
            _scene = DemoScene(info);
            // Live: a demo that was out of view carries on at the new time instead of replaying what it missed.
            // A designed effect's demo looks for edits of its design about four times a second, not in every frame:
            // that check writes the design's layers out, on the UI thread, for every demo in view.
            _renderer = new ShowRenderer(Show ?? new Show(), Geometry) { LiveMode = true, MusicAt = MusicAt, DesignCheckEvery = 4 };
        }
        _renderer!.RenderScene(_scene, t, MusicAt(t), _frame);
        return _frame;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Back, new Rect(Bounds.Size));
        ReadOnlySpan<Rgb> frame;
        try { frame = RenderFrame(Clock.Elapsed.TotalSeconds); }
        catch (Exception) { return; } // a demo that cannot be drawn stays dark; the list must not take the app down
        double w = Bounds.Width / Columns, h = Bounds.Height / Rows;
        for (int i = 0; i < frame.Length; i++)
        {
            var c = frame[i];
            if (!(c.R > 0 || c.G > 0 || c.B > 0)) continue;
            // Row 0 is the bottom. Cells overlap by a hair so no seams show between them.
            context.FillRectangle(new ImmutableSolidColorBrush(Color.FromRgb(Level(c.R), Level(c.G), Level(c.B))),
                new Rect(i % Columns * w, (Rows - 1 - i / Columns) * h, w + 0.5, h + 0.5));
        }

        // Linear 0..1 → screen; square root stands in for the sRGB curve, as in the 3D view.
        static byte Level(float v) => v > 0f ? (byte)(MathF.Sqrt(MathF.Min(v, 1f)) * 255f + 0.5f) : (byte)0;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Live.Add(this);
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(1 / FramesPerSecond), DispatcherPriority.Background, (_, _) =>
        {
            foreach (var demo in Live)
                if (demo.IsEffectivelyVisible) demo.InvalidateVisual();
        });
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Live.Remove(this);
        if (Live.Count == 0) _timer?.Stop();
    }
}

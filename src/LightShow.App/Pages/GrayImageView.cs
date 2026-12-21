using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>Shows a <see cref="GrayImage"/> (the camera preview), scaled to fit.</summary>
public sealed class GrayImageView : Control
{
    public static readonly StyledProperty<GrayImage?> SourceProperty = AvaloniaProperty.Register<GrayImageView, GrayImage?>(nameof(Source));
    public GrayImage? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Run with the picture's pixel (a <see cref="System.Numerics.Vector2"/>) the user clicked.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> ClickCommandProperty =
        AvaloniaProperty.Register<GrayImageView, System.Windows.Input.ICommand?>(nameof(ClickCommand));
    public System.Windows.Input.ICommand? ClickCommand { get => GetValue(ClickCommandProperty); set => SetValue(ClickCommandProperty, value); }

    /// <summary>The picture's pixel under a point of the control, or null outside the picture.</summary>
    public System.Numerics.Vector2? PixelAt(Point p)
    {
        if (Source is not { Width: > 0, Height: > 0 } src) return null;
        double scale = Math.Min(Bounds.Width / src.Width, Bounds.Height / src.Height);
        double x = (p.X - (Bounds.Width - src.Width * scale) / 2) / scale, y = (p.Y - (Bounds.Height - src.Height * scale) / 2) / scale;
        return x >= 0 && y >= 0 && x < src.Width && y < src.Height ? new System.Numerics.Vector2((float)x - 0.5f, (float)y - 0.5f) : null;
    }

    protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (PixelAt(e.GetPosition(this)) is { } pixel && ClickCommand is { } command && command.CanExecute(pixel)) command.Execute(pixel);
    }

    private WriteableBitmap? _bitmap;
    private byte[] _bgra = [];

    static GrayImageView() => AffectsRender<GrayImageView>(SourceProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourceProperty || Source is not { Width: > 0, Height: > 0 } src) return;

        if (_bitmap == null || _bitmap.PixelSize.Width != src.Width || _bitmap.PixelSize.Height != src.Height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(src.Width, src.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            _bgra = new byte[src.Width * 4];
        }
        using var fb = _bitmap.Lock();
        for (int y = 0; y < src.Height; y++)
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

    public override void Render(DrawingContext context)
    {
        if (_bitmap == null || Source == null) return;
        double scale = Math.Min(Bounds.Width / _bitmap.PixelSize.Width, Bounds.Height / _bitmap.PixelSize.Height);
        double w = _bitmap.PixelSize.Width * scale, h = _bitmap.PixelSize.Height * scale;
        context.DrawImage(_bitmap, new Rect((Bounds.Width - w) / 2, (Bounds.Height - h) / 2, w, h));
    }
}

using FlashCap;
using LightShow.App.Platform;
using LightShow.Scanning;
using SkiaSharp;

namespace LightShow.App.Desktop.Platform;

/// <summary>Webcam frames through FlashCap (DirectShow on Windows, V4L2 on Linux).</summary>
// FlashCap has no camera controls; on Windows the exposure is set through DirectShow beside it. White balance stays automatic
// (it does not matter for gray frames). ponytail: no exposure control on Linux; add V4L2 controls when someone scans there.
public sealed class FlashCapCameraSource : ICameraSource
{
    private readonly Lock _gate = new();
    private List<CaptureDeviceDescriptor> _descriptors = [];
    private CaptureDevice? _device;
    private TaskCompletionSource<GrayImage>? _next;
    private DirectShowExposure? _exposure;
    private bool _fixed;
    private int _generation; // counts starts and stops: a start that finds it changed was stopped while it opened

    public (int Min, int Max)? ExposureRange => OperatingSystem.IsWindows() && _exposure is { } e ? (e.Min, e.Max) : null;
    public bool SetExposure(int? value)
    {
        if (!OperatingSystem.IsWindows() || _exposure is not { } control) return false;
        if (value == null) control.HoldFocus(false);
        bool taken = control.Set(value);
        _fixed = taken && value != null;
        return taken;
    }

    /// <summary>Stops the autofocus where it is (in a dark room it would hunt every time the lights change). The exposure
    /// is only fixed by <see cref="SetExposure"/>; an automatic one cannot be frozen here, and then this is false.</summary>
    public bool LockExposureAndWhiteBalance() =>
        OperatingSystem.IsWindows() && _exposure is { } control && control.HoldFocus(true) && _fixed;
    public void UnlockExposureAndWhiteBalance()
    {
        if (OperatingSystem.IsWindows()) _exposure?.HoldFocus(false);
    }
    public int Orientation => 0;

    public event Action<GrayImage>? FrameArrived;
    public bool IsRunning => _device != null;

    public IReadOnlyList<string> ListCameras()
    {
        _descriptors = [.. new CaptureDevices().EnumerateDescriptors().Where(d => Formats(d).Any())];
        return [.. _descriptors.Select(d => d.Name)];
    }

    private static IEnumerable<VideoCharacteristics> Formats(CaptureDeviceDescriptor d) =>
        d.Characteristics.Where(c => c.PixelFormat != PixelFormats.Unknown);

    public async Task StartAsync(int cameraIndex, CancellationToken ct = default)
    {
        await StopAsync();
        if (_descriptors.Count == 0) ListCameras();
        if (cameraIndex < 0 || cameraIndex >= _descriptors.Count) throw new InvalidOperationException("No such camera.");
        var descriptor = _descriptors[cameraIndex];
        // The largest picture up to 1280 wide (more pixels between neighbouring LEDs), at its fastest rate.
        var format = Formats(descriptor)
            .OrderBy(c => c.Width > 1280)
            .ThenByDescending(c => c.Width * c.Height)
            .ThenByDescending(c => (double)c.FramesPerSecond.Numerator / c.FramesPerSecond.Denominator)
            .First();
        int mine = Interlocked.Increment(ref _generation);
        var device = await descriptor.OpenAsync(format, OnFrame, ct);
        try
        {
            await device.StartAsync(ct);
            // Stopped (or started again) while the webcam was opening, which can take long: this one must not run on.
            if (mine != Volatile.Read(ref _generation)) throw new OperationCanceledException("The camera was stopped while it was starting.");
        }
        catch
        {
            try { await device.StopAsync(); }
            catch (Exception) { /* it never started */ }
            await device.DisposeAsync();
            throw;
        }
        _device = device;
        _exposure = OperatingSystem.IsWindows() ? DirectShowExposure.Open(descriptor.Name) : null;
    }

    public async Task StopAsync()
    {
        Interlocked.Increment(ref _generation);
        if (Interlocked.Exchange(ref _device, null) is not { } device) return;
        try
        {
            SetExposure(null); // do not leave the webcam dark for the next program
            if (OperatingSystem.IsWindows()) Interlocked.Exchange(ref _exposure, null)?.Release();
        }
        finally // whatever happens above: the camera must not stay on
        {
            try { await device.StopAsync(); }
            finally { await device.DisposeAsync(); }
        }
    }

    public Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
    {
        if (_device == null) throw new InvalidOperationException("The camera is not running.");
        TaskCompletionSource<GrayImage> next;
        lock (_gate) next = _next ??= new TaskCompletionSource<GrayImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Wait(next.Task, ct);
    }

    private static async Task<GrayImage> Wait(Task<GrayImage> frame, CancellationToken ct)
    {
        // A camera that stops delivering must not hang the scan with the lights on.
        try { return await frame.WaitAsync(TimeSpan.FromSeconds(5), ct); }
        catch (TimeoutException) { throw new TimeoutException("The camera delivers no pictures."); }
    }

    private void OnFrame(PixelBufferScope scope)
    {
        try
        {
            using var decoded = SKBitmap.Decode(scope.Buffer.ExtractImage()); // a JPEG or BMP file image
            if (decoded == null) return;
            using var bgra = decoded.ColorType == SKColorType.Bgra8888 ? null : decoded.Copy(SKColorType.Bgra8888);
            var bitmap = bgra ?? decoded;
            int w = bitmap.Width, h = bitmap.Height, stride = bitmap.RowBytes;
            var src = bitmap.GetPixelSpan();
            var gray = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                var row = src.Slice(y * stride, w * 4);
                for (int x = 0; x < w; x++)
                    gray[y * w + x] = (byte)((row[4 * x] * 29 + row[4 * x + 1] * 150 + row[4 * x + 2] * 77) >> 8);
            }

            var image = new GrayImage(w, h, gray);
            TaskCompletionSource<GrayImage>? waiting;
            lock (_gate) (waiting, _next) = (_next, null);
            waiting?.TrySetResult(image); // gray only: a scan keeps dozens of these
            if (FrameArrived is not { } show) return;
            var color = new byte[w * h * 4];
            for (int y = 0; y < h; y++) src.Slice(y * stride, w * 4).CopyTo(color.AsSpan(y * w * 4));
            show(new GrayImage(w, h, gray) { Bgra = color });
        }
        catch (Exception)
        {
            // A damaged frame is skipped; the next one comes in a moment.
        }
    }
}

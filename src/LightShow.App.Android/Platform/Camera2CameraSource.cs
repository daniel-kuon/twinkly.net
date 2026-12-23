using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Hardware.Display;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Android.Views;
using LightShow.App.Platform;
using LightShow.Scanning;

namespace LightShow.App.Android.Platform;

/// <summary>The phone's cameras through Camera2: the Y plane of YUV frames as gray images, turned upright for the way the
/// phone is held at that moment.</summary>
// Not run on a device yet. The activity stops the camera when the app goes to the background. ponytail: the front
// camera is not mirrored, so a wall scanned with it comes out mirrored - the back cameras are listed first.
public sealed class Camera2CameraSource(Func<Activity?> activity) : ICameraSource
{
    private const int PermissionRequest = 7301;
    private static TaskCompletionSource<bool>? _permission;

    /// <summary>Called by the activity from OnRequestPermissionsResult.</summary>
    public static void OnPermissionResult(int requestCode, Permission[] results)
    {
        if (requestCode == PermissionRequest) _permission?.TrySetResult(results.Length > 0 && results[0] == Permission.Granted);
    }

    private readonly Lock _gate = new();
    private string[] _ids = [];
    private HandlerThread? _thread;
    private Handler? _handler;
    private CameraDevice? _camera;
    private CameraCaptureSession? _session;
    private ImageReader? _reader;
    private CaptureRequest.Builder? _request;
    private TaskCompletionSource<GrayImage>? _next;
    private byte[] _plane = [];
    private int _sensorOrientation, _orientation;
    private bool _front;
    private long _shown;

    public event Action<GrayImage>? FrameArrived;
    public bool IsRunning => _session != null;
    public int Orientation => _orientation;
    /// <summary>Exposure compensation steps (the camera's automatic exposure, made darker or brighter).</summary>
    public (int Min, int Max)? ExposureRange { get; private set; }

    private static CameraManager Manager => Application.Context.GetSystemService(Context.CameraService).JavaCast<CameraManager>()!;
    private static int Int(Java.Lang.Object? value) => value.JavaCast<Java.Lang.Number>()!.IntValue();
    private static bool IsFront(string id) => Int(Manager.GetCameraCharacteristics(id).Get(CameraCharacteristics.LensFacing)) == (int)LensFacing.Front;

    public IReadOnlyList<string> ListCameras()
    {
        _ids = [.. Manager.GetCameraIdList().OrderBy(IsFront)];
        return [.. _ids.Select(id => $"{(IsFront(id) ? "Front" : "Back")} camera {id}")];
    }

    public async Task StartAsync(int cameraIndex, CancellationToken ct = default)
    {
        await StopAsync();
        if (_ids.Length == 0) ListCameras();
        if (cameraIndex < 0 || cameraIndex >= _ids.Length) throw new InvalidOperationException("No such camera.");
        await EnsurePermissionAsync(ct);
        // Outside the try: a start that is given up completes them, so that a camera or session that arrives late is
        // closed by its callback instead of being left open with nobody holding it.
        var opened = new TaskCompletionSource<CameraDevice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var configured = new TaskCompletionSource<CameraCaptureSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string id = _ids[cameraIndex];
            var characteristics = Manager.GetCameraCharacteristics(id);
            _sensorOrientation = Int(characteristics.Get(CameraCharacteristics.SensorOrientation));
            _front = IsFront(id);
            ExposureRange = characteristics.Get(CameraCharacteristics.ControlAeCompensationRange).JavaCast<global::Android.Util.Range>() is { } range
                            && Int(range.Lower) < Int(range.Upper) ? (Int(range.Lower), Int(range.Upper)) : null;
            // The largest picture up to 1280 wide, as on the desktop.
            var size = characteristics.Get(CameraCharacteristics.ScalerStreamConfigurationMap).JavaCast<StreamConfigurationMap>()!
                .GetOutputSizes((int)ImageFormatType.Yuv420888)!
                .OrderBy(s => s.Width > 1280).ThenByDescending(s => (long)s.Width * s.Height).First();

            _thread = new HandlerThread("camera");
            _thread.Start();
            _handler = new Handler(_thread.Looper!);
            _reader = ImageReader.NewInstance(size.Width, size.Height, ImageFormatType.Yuv420888, 2);
            _reader.SetOnImageAvailableListener(new ImageListener(this), _handler);

            Manager.OpenCamera(id, new DeviceCallback(opened), _handler);
            _camera = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            _camera.CreateCaptureSession([_reader.Surface!], new SessionCallback(configured), _handler);
            var session = await configured.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            _request = _camera.CreateCaptureRequest(CameraTemplate.Preview);
            _request.AddTarget(_reader.Surface!);
            _session = session;
            if (!Apply()) throw new InvalidOperationException("The camera did not start.");
        }
        catch (Exception e)
        {
            // Also when cancelled (the screen was left while the camera was starting): what is open is closed.
            // One that arrived when the wait for it had already ended is taken here, so that StopAsync closes it.
            if (!opened.TrySetCanceled() && opened.Task.IsCompletedSuccessfully) _camera ??= opened.Task.Result;
            if (!configured.TrySetCanceled() && configured.Task.IsCompletedSuccessfully) _session ??= configured.Task.Result;
            await StopAsync();
            if (e is System.OperationCanceledException) throw;
            throw new InvalidOperationException($"The camera could not be started: {e.Message}", e);
        }
    }

    public Task StopAsync()
    {
        var (session, camera, reader, thread) = (_session, _camera, _reader, _thread);
        (_session, _camera, _reader, _thread, _handler, _request, ExposureRange) = (null, null, null, null, null, null, null);
        try
        {
            session?.Close();
            camera?.Close();
            reader?.Close();
            thread?.QuitSafely();
        }
        catch (Java.Lang.Exception) { } // already gone
        return Task.CompletedTask;
    }

    /// <summary>Sends the request as it is now to the camera, for every frame from here on.</summary>
    private bool Apply()
    {
        if (_session is not { } session || _request is not { } request) return false;
        try
        {
            session.SetRepeatingRequest(request.Build(), null, _handler);
            return true;
        }
        catch (Java.Lang.Exception) { return false; } // camera disconnected or session closed
    }

    public bool SetExposure(int? value)
    {
        if (_request is not { } request || ExposureRange is not var (min, max)) return false;
        request.Set(CaptureRequest.ControlAeExposureCompensation!, Java.Lang.Integer.ValueOf(Math.Clamp(value ?? 0, min, max)));
        if (value == null) Automatic(request);
        return Apply();
    }

    public bool LockExposureAndWhiteBalance()
    {
        if (_request is not { } request) return false;
        request.Set(CaptureRequest.ControlAeLock!, Java.Lang.Boolean.True);
        request.Set(CaptureRequest.ControlAwbLock!, Java.Lang.Boolean.True);
        // Auto without a trigger: the lens stays where the continuous focus left it.
        request.Set(CaptureRequest.ControlAfMode!, Java.Lang.Integer.ValueOf((int)ControlAFMode.Auto));
        return Apply();
    }

    public void UnlockExposureAndWhiteBalance()
    {
        if (_request is not { } request) return;
        Automatic(request);
        Apply();
    }

    private static void Automatic(CaptureRequest.Builder request)
    {
        request.Set(CaptureRequest.ControlAeLock!, Java.Lang.Boolean.False);
        request.Set(CaptureRequest.ControlAwbLock!, Java.Lang.Boolean.False);
        request.Set(CaptureRequest.ControlAfMode!, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture));
    }

    public Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
    {
        if (_session == null) throw new InvalidOperationException("The camera is not running.");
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

    /// <summary>Asks for the camera permission if the app does not have it. Callers do this before
    /// <see cref="StartAsync"/> so that the user's thinking time does not count against the camera's time to open.</summary>
    public async Task EnsurePermissionAsync(CancellationToken ct = default)
    {
        if (Application.Context.CheckSelfPermission(Manifest.Permission.Camera) == Permission.Granted) return;
        var asking = activity() ?? throw new InvalidOperationException("The camera permission cannot be asked for now. Open the app and try again.");
        var answer = _permission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        asking.RunOnUiThread(() => asking.RequestPermissions([Manifest.Permission.Camera], PermissionRequest));
        if (!await answer.Task.WaitAsync(ct))
            throw new InvalidOperationException("Scanning needs the camera. Allow it for LightShow in the system settings.");
    }

    /// <summary>Degrees the display is turned from the phone's natural orientation.</summary>
    private static int DisplayRotation() =>
        (int)(Application.Context.GetSystemService(Context.DisplayService).JavaCast<DisplayManager>()?.GetDisplay(Display.DefaultDisplay)?.Rotation
              ?? SurfaceOrientation.Rotation0) * 90;

    private void OnImage(ImageReader reader)
    {
        using var image = reader.AcquireLatestImage();
        if (image == null) return;
        try
        {
            var y = image.GetPlanes()![0]; // luminance
            var buffer = y.Buffer!;
            int length = buffer.Remaining();
            if (_plane.Length < length) _plane = new byte[length];
            buffer.Get(_plane, 0, length);
            // Per frame: the phone may be turned between two stops (and the picture changes its size with it).
            int turn = FrameOps.UprightRotation(_sensorOrientation, DisplayRotation(), _front);
            var gray = FrameOps.Rotate(FrameOps.FromPlane(_plane.AsSpan(0, length), image.Width, image.Height, y.RowStride, y.PixelStride), turn);
            _orientation = turn;

            TaskCompletionSource<GrayImage>? waiting;
            lock (_gate) (waiting, _next) = (_next, null);
            waiting?.TrySetResult(gray); // gray only: a scan keeps dozens of these
            // In colour to look at, at most 15 a second: turning every frame into colour would keep a phone busy.
            if (FrameArrived is not { } show || System.Diagnostics.Stopwatch.GetElapsedTime(_shown) < TimeSpan.FromMilliseconds(66)) return;
            _shown = System.Diagnostics.Stopwatch.GetTimestamp();
            var (u, v) = (image.GetPlanes()![1], image.GetPlanes()![2]);
            byte[] Bytes(Image.Plane plane)
            {
                var bytes = new byte[plane.Buffer!.Remaining()];
                plane.Buffer.Get(bytes, 0, bytes.Length);
                return bytes;
            }
            var color = FrameOps.ToBgra(FrameOps.FromPlane(_plane.AsSpan(0, length), image.Width, image.Height, y.RowStride, y.PixelStride).Pixels,
                Bytes(u), Bytes(v), image.Width, image.Height, u.RowStride, u.PixelStride);
            show(new GrayImage(gray.Width, gray.Height, gray.Pixels) { Bgra = FrameOps.RotateBgra(color, image.Width, image.Height, turn) });
        }
        catch (Exception)
        {
            // A frame that cannot be read is skipped; the next one comes in a moment.
        }
        finally
        {
            image.Close();
        }
    }

    private sealed class ImageListener(Camera2CameraSource owner) : Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        public void OnImageAvailable(ImageReader? reader)
        {
            if (reader != null) owner.OnImage(reader);
        }
    }

    private sealed class DeviceCallback(TaskCompletionSource<CameraDevice> opened) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera)
        {
            if (!opened.TrySetResult(camera)) camera.Close(); // the start was given up: nobody else would close it
        }

        public override void OnDisconnected(CameraDevice camera)
        {
            camera.Close();
            opened.TrySetException(new InvalidOperationException("The camera is in use by another app."));
        }

        public override void OnError(CameraDevice camera, CameraError error)
        {
            camera.Close();
            opened.TrySetException(new InvalidOperationException($"Camera error: {error}."));
        }
    }

    private sealed class SessionCallback(TaskCompletionSource<CameraCaptureSession> configured) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session)
        {
            if (!configured.TrySetResult(session)) session.Close(); // the start was given up
        }
        public override void OnConfigureFailed(CameraCaptureSession session) =>
            configured.TrySetException(new InvalidOperationException("The camera does not deliver this picture format."));
    }
}

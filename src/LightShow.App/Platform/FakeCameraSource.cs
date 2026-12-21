using System.Numerics;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Simulation;

namespace LightShow.App.Platform;

/// <summary>A camera for tests and demo mode: looks at a <see cref="VirtualDevice"/> and delivers the rendered frame
/// (<see cref="SyntheticFrames"/>) that matches what the device shows now. Anything that is not a scan pattern is dark.</summary>
public sealed class FakeCameraSource : ICameraSource
{
    private readonly VirtualDevice _device;
    private readonly CodeBook _codes;
    private readonly StopCapture _sensor; // as the sensor sees it: turned back by Orientation
    private bool _patternSeen;

    /// <param name="frames">Upright frames of one stop, rendered for <paramref name="codes"/>.</param>
    /// <param name="sensorRotation">Clockwise degrees the frames must be turned to stand upright, as for a phone whose sensor
    /// is mounted sideways. The source turns them, as a real one does; 0 = the sensor is upright.</param>
    public FakeCameraSource(VirtualDevice device, StopCapture frames, CodeBook codes, int sensorRotation = 0)
    {
        GrayImage Raw(GrayImage upright) => FrameOps.Rotate(upright, -sensorRotation);
        (_device, _codes, Orientation) = (device, codes, sensorRotation);
        _sensor = new StopCapture(Raw(frames.AllOnStart), Raw(frames.AllOff), [.. frames.PatternFrames.Select(Raw)], Raw(frames.AllOnEnd));
    }

    /// <summary>The frames of a camera 2 m in front of the device's LEDs laid out as a flat grid, 8 per row, 10 cm apart, the
    /// string running back and forth
    /// (640 x 480; up to about 100 LEDs fit the picture).</summary>
    public static StopCapture WallFrames(int leds, CodeBook codes, double shakePx = 0, int seed = 1) => SyntheticFrames.Render(
        new SyntheticTree(
            [.. Enumerable.Range(0, leds).Select(i => new Vector3((i / 8 % 2 == 0 ? i % 8 : 7 - i % 8) * 0.1f - 0.35f, i / 8 * 0.1f + 0.8f, 0))],
            [.. Enumerable.Repeat(Vector3.UnitZ, leds)]),
        SimCamera.LookAt(new Vector3(0, 1, 2), new Vector3(0, 1, 0), 600, 640, 480), codes, shakePx, 0, seed);

    public int Orientation { get; }
    public bool IsRunning { get; private set; }
    public bool Locked { get; private set; }
    public (int Min, int Max)? ExposureRange => null;
    public bool SetExposure(int? value) => false;
    public bool LockExposureAndWhiteBalance() => Locked = true;
    public event Action<GrayImage>? FrameArrived;
    public IReadOnlyList<string> ListCameras() => ["Demo camera"];
    public Task StartAsync(int cameraIndex, CancellationToken ct = default) { (IsRunning, Locked) = (true, false); return Task.CompletedTask; }
    public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }

    public Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var image = FrameOps.Rotate(Current(), Orientation);
        FrameArrived?.Invoke(image);
        return Task.FromResult(image);
    }

    private GrayImage Current()
    {
        if (_device.IsOff || _device.SentFrames.Count == 0) { _patternSeen = false; return _sensor.AllOff; }
        var lit = _device.SentFrames[^1].Select(c => c != Rgb.Black).ToArray();
        if (lit.Length != _codes.Count || !lit.Contains(true)) return _sensor.AllOff;
        if (!lit.Contains(false)) return _patternSeen ? _sensor.AllOnEnd : _sensor.AllOnStart;
        for (int bit = 0; bit < _codes.Bits; bit++)
            if (_codes.PatternFrame(bit).AsSpan().SequenceEqual(lit)) { _patternSeen = true; return _sensor.PatternFrames[bit]; }
        return _sensor.AllOff;
    }
}

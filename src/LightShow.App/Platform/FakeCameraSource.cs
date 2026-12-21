using System.Numerics;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Simulation;

namespace LightShow.App.Platform;

/// <summary>A camera for tests and demo mode: looks at one or more <see cref="VirtualDevice"/>s (their LEDs one after the other) and delivers the rendered frame
/// (<see cref="SyntheticFrames"/>) that matches what the device shows now. Anything that is not a scan pattern is dark.</summary>
public sealed class FakeCameraSource : ICameraSource
{
    private readonly IReadOnlyList<VirtualDevice> _devices;
    private readonly CodeBook _codes;
    private readonly StopCapture _sensor; // as the sensor sees it: turned back by Orientation
    private bool _patternSeen;

    /// <param name="frames">Upright frames of one stop, rendered for <paramref name="codes"/>.</param>
    /// <param name="sensorRotation">Clockwise degrees the frames must be turned to stand upright, as for a phone whose sensor
    /// is mounted sideways. The source turns them, as a real one does; 0 = the sensor is upright.</param>
    public FakeCameraSource(VirtualDevice device, StopCapture frames, CodeBook codes, int sensorRotation = 0)
        : this([device], frames, codes, sensorRotation) { }

    public FakeCameraSource(IReadOnlyList<VirtualDevice> devices, StopCapture frames, CodeBook codes, int sensorRotation = 0)
    {
        GrayImage Raw(GrayImage upright) => FrameOps.Rotate(upright, -sensorRotation);
        (_devices, _codes, Orientation) = (devices, codes, sensorRotation);
        _sensor = new StopCapture(Raw(frames.AllOnStart), Raw(frames.AllOff), [.. frames.PatternFrames.Select(Raw)], Raw(frames.AllOnEnd));
    }

    /// <summary>A camera that sees whatever is lit: <paramref name="render"/> gets which LEDs are on (all devices, one
    /// after the other) and gives the upright frame. For lights that show something else than scan patterns.</summary>
    public FakeCameraSource(IReadOnlyList<VirtualDevice> devices, Func<IReadOnlyList<bool>, GrayImage> render)
    {
        (_devices, _render, _codes) = (devices, render, CodeBook.Create(1));
        _sensor = new StopCapture(Empty, Empty, [], Empty);
    }

    private static readonly GrayImage Empty = new(0, 0, []);
    private readonly Func<IReadOnlyList<bool>, GrayImage>? _render;

    /// <summary>The frames of a camera 2 m in front of the LEDs laid out as a flat grid, the string running back and forth:
    /// up to 96 LEDs 8 per row and 10 cm apart, more in a grid 1.6 m wide (640 x 480).</summary>
    public static StopCapture WallFrames(int leds, CodeBook codes, double shakePx = 0, int seed = 1)
    {
        int perRow = leds <= 96 ? 8 : (int)Math.Ceiling(Math.Sqrt(leds * 4 / 3.0)), rows = (leds + perRow - 1) / perRow;
        float step = perRow == 8 ? 0.1f : 1.6f / perRow;
        return SyntheticFrames.Render(
            new SyntheticTree(
                [.. Enumerable.Range(0, leds).Select(i => new Vector3(
                    ((i / perRow % 2 == 0 ? i % perRow : perRow - 1 - i % perRow) - (perRow - 1) / 2f) * step, 1 + (i / perRow - (rows - 1) / 2f) * step, 0))],
                [.. Enumerable.Repeat(Vector3.UnitZ, leds)]),
            SimCamera.LookAt(new Vector3(0, 1, 2), new Vector3(0, 1, 0), 600, 640, 480), codes, shakePx, 0, seed);
    }

    /// <summary>The frames of stop <paramref name="stop"/> (0, 1, 2, …) of a walk around a 2 m cone-shaped tree with this
    /// many LEDs, hand shake included (1280 x 720). Eight stops go once around; later ones stand elsewhere.</summary>
    public static StopCapture TreeFrames(int leds, CodeBook codes, int stop) => SyntheticFrames.Render(
        SyntheticTree.Cone(leds), SimCamera.Ring(8, seed: 1 + stop / 8)[stop % 8], codes, 2, 0.2, seed: stop + 1);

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
        if (_render != null)
            return _render([.. _devices.SelectMany(d => d.IsOff || d.SentFrames.Count == 0 ? new Rgb[d.PixelCount] : d.SentFrames[^1]).Select(c => c != Rgb.Black)]);
        if (_devices.Any(d => d.IsOff || d.SentFrames.Count == 0)) { _patternSeen = false; return _sensor.AllOff; }
        var lit = _devices.SelectMany(d => d.SentFrames[^1]).Select(c => c != Rgb.Black).ToArray();
        if (lit.Length != _codes.Count || !lit.Contains(true)) return _sensor.AllOff;
        if (!lit.Contains(false)) return _patternSeen ? _sensor.AllOnEnd : _sensor.AllOnStart;
        for (int bit = 0; bit < _codes.Bits; bit++)
            if (_codes.PatternFrame(bit).AsSpan().SequenceEqual(lit)) { _patternSeen = true; return _sensor.PatternFrames[bit]; }
        return _sensor.AllOff;
    }
}

using System.Numerics;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Tests;

public sealed class StopCaptureTests
{
    private const int Leds = 40;
    private static readonly CodeBook Codes = CodeBook.Create(Leds);
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly Installation _inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", Leds, ColorFormat.Rgb)]);

    private Task<StopResult> Capture(ICameraSource camera, StopCaptureService? service = null, Action<string>? progress = null, CancellationToken ct = default) =>
        (service ?? new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1] }).CaptureAsync(_inst, new Dictionary<string, ILightDevice> { ["dev"] = _device }, camera, progress, ct);

    private static void AssertSame(StopObservations expected, StopObservations actual)
    {
        Assert.Equal((expected.Width, expected.Height, expected.DriftPixels), (actual.Width, actual.Height, actual.DriftPixels));
        Assert.Equal(expected.ById.OrderBy(o => o.Key), actual.ById.OrderBy(o => o.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_gives_what_decoding_the_frames_directly_gives_and_leaves_the_lights_off(bool fixedHold)
    {
        var frames = FakeCameraSource.WallFrames(Leds, Codes, shakePx: 3);
        var camera = new FakeCameraSource(_device, frames, Codes);

        var stop = await Capture(camera, new StopCaptureService { WaitForChange = !fixedHold, Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1] }, ct: TestContext.Current.CancellationToken);

        AssertSame(StopDecoder.Decode(frames, Codes), stop.Observations);
        Assert.Equal(Leds, stop.Observations.ById.Count);
        Assert.False(stop.Retake);
        Assert.True(camera.Locked);
        Assert.True(_device.IsOff);
        Assert.Empty(_device.SolidColors); // full frames only
        Assert.Equal(Codes.Bits + 3, _device.SentFrames.Count); // one per picture; the lights are already on for the first
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task A_camera_with_a_turned_sensor_delivers_upright_frames_that_decode_the_same(int sensorRotation)
    {
        var frames = FakeCameraSource.WallFrames(Leds, Codes);
        var camera = new FakeCameraSource(_device, frames, Codes, sensorRotation);

        var stop = await Capture(camera, ct: TestContext.Current.CancellationToken);

        Assert.Equal(sensorRotation, camera.Orientation);
        Assert.Equal((640, 480), (stop.Passes[0].Capture.AllOff.Width, stop.Passes[0].Capture.AllOff.Height));
        AssertSame(StopDecoder.Decode(frames, Codes), stop.Observations);
    }

    [Fact]
    public void Frames_that_are_not_upright_still_decode_to_the_same_leds_at_turned_pixels()
    {
        var frames = FakeCameraSource.WallFrames(Leds, Codes);
        GrayImage Turn(GrayImage i) => FrameOps.Rotate(i, 90);
        var upright = StopDecoder.Decode(frames, Codes);

        var turned = StopDecoder.Decode(new StopCapture(Turn(frames.AllOnStart), Turn(frames.AllOff), [.. frames.PatternFrames.Select(Turn)], Turn(frames.AllOnEnd)), Codes);

        Assert.Equal((480, 640), (turned.Width, turned.Height));
        Assert.Equal(upright.ById.Keys.Order(), turned.ById.Keys.Order());
        foreach (var (id, o) in upright.ById)
            Assert.True(Vector2.Distance(new Vector2(479 - o.Pixel.Y, o.Pixel.X), turned.ById[id].Pixel) < 0.01f);
    }

    [Fact]
    public async Task Camera_movement_above_the_threshold_flags_the_stop_for_a_retake()
    {
        var frames = FakeCameraSource.WallFrames(Leds, Codes, shakePx: 6);
        float drift = StopDecoder.Decode(frames, Codes).DriftPixels;
        Assert.InRange(drift, 0.5f, 20f);

        var strict = await Capture(new FakeCameraSource(_device, frames, Codes), new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1], RetakeDriftPixels = drift / 2 }, ct: TestContext.Current.CancellationToken);
        var loose = await Capture(new FakeCameraSource(_device, frames, Codes), new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1], RetakeDriftPixels = drift * 2 }, ct: TestContext.Current.CancellationToken);

        Assert.True(strict.Retake);
        Assert.Equal(drift, strict.Observations.DriftPixels);
        Assert.False(loose.Retake);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_in_the_middle_of_a_stop_leaves_the_lights_off(bool fixedHold)
    {
        using var cancel = new CancellationTokenSource();
        var camera = new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Capture(camera,
            new StopCaptureService { WaitForChange = !fixedHold, Hold = TimeSpan.FromMilliseconds(1), Warmup = TimeSpan.Zero, PassGains = [1] },
            s => { if (s.StartsWith("Capturing 5/")) cancel.Cancel(); }, cancel.Token));

        Assert.InRange(_device.SentFrames.Count, 4, 5);
        Assert.Contains(_device.SentFrames[^1], c => c != Rgb.Black); // it was lit when the cancel came
        Assert.True(_device.IsOff);
    }

    /// <summary>Delivers the frames of the inner camera; once the two reference pictures are taken, with a bright spot that
    /// jumps around beside the lights (someone walks into the picture).</summary>
    private sealed class Disturbed(FakeCameraSource inner, bool lightsChange) : ICameraSource
    {
        private int _n;
        public int Frames => _n;
        public async Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
        {
            var frame = await inner.NextFrameAsync(ct);
            if (!lightsChange && _n >= 4) return _still!; // after the two reference pictures the lights seem stuck
            var pixels = (byte[])frame.Pixels.Clone();
            for (int y = 0; y < 30 && _n >= 4; y++) Array.Fill(pixels, (byte)200, y * 640 + (_n * 37 % 5) * 40, 30); // top rows; the grid starts lower
            _n++;
            return _still = new GrayImage(640, 480, pixels);
        }
        private GrayImage? _still;
        public IReadOnlyList<string> ListCameras() => inner.ListCameras();
        public Task StartAsync(int cameraIndex, CancellationToken ct = default) => inner.StartAsync(cameraIndex, ct);
        public Task StopAsync() => inner.StopAsync();
        public bool IsRunning => inner.IsRunning;
        public (int Min, int Max)? ExposureRange => null;
        public bool SetExposure(int? value) => false;
        public bool LockExposureAndWhiteBalance() => false;
        public int Orientation => 0;
        public event Action<GrayImage>? FrameArrived { add { } remove { } }
    }

    [Fact]
    public async Task Movement_beside_the_lights_is_not_taken_for_a_pattern_change()
    {
        var camera = new Disturbed(new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes), lightsChange: true);

        var stop = await Capture(camera, ct: TestContext.Current.CancellationToken);

        Assert.Equal(Leds, stop.Observations.ById.Count);
        Assert.Equal(2 * (Codes.Bits + 3), camera.Frames); // two frames per picture: no waiting for the spot to hold still
    }

    [Fact]
    public async Task A_camera_that_never_shows_the_change_is_read_after_the_longest_hold()
    {
        var camera = new Disturbed(new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes), lightsChange: false);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var stop = await Capture(camera, new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1], MaxHold = TimeSpan.FromMilliseconds(20) }, ct: TestContext.Current.CancellationToken);

        Assert.Empty(stop.Observations.ById);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(20 * (Codes.Bits + 1)));
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task Two_passes_send_the_patterns_twice_the_second_brighter_and_give_the_same_leds()
    {
        var frames = FakeCameraSource.WallFrames(Leds, Codes, shakePx: 3);

        var stop = await Capture(new FakeCameraSource(_device, frames, Codes),
            new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, Brightness = 0.4f }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, stop.Passes.Count);
        Assert.Equal(2 * (Codes.Bits + 3), _device.SentFrames.Count);
        Assert.Equal(0.4f, _device.SentFrames[0].Max(c => c.R), 3);
        Assert.Equal(0.8f, _device.SentFrames[^1].Max(c => c.R), 3);
        Assert.Equal(Leds, stop.Observations.ById.Count);
        Assert.All(stop.Observations.ById, o => Assert.True(Vector2.Distance(o.Value.Pixel, stop.Passes[0].Observations.ById[o.Key].Pixel) < 0.01f));
        Assert.True(_device.IsOff);
    }

    private static StopObservations Seen(params (int Id, float X, float Y)[] leds) =>
        new(640, 480, leds.ToDictionary(l => l.Id, l => new Observation(new Vector2(l.X, l.Y), 1)), 0);

    [Fact]
    public void Passes_are_merged_in_the_first_ones_picture_and_leds_they_disagree_on_are_left_out()
    {
        // The second pass: camera moved by (10, -5); LED 4 somewhere else, LED 5 new, LED 0 missing.
        var first = Seen((0, 100, 100), (1, 200, 100), (2, 300, 180), (3, 150, 300), (4, 400, 400));
        var second = Seen((1, 210, 95), (2, 310, 175), (3, 160, 295), (4, 440, 395), (5, 510, 195)) with { DriftPixels = 2 };

        var merged = StopCaptureService.Merge(first, second, 4);

        Assert.Equal([0, 1, 2, 3, 5], merged.ById.Keys.Order());
        Assert.True(Vector2.Distance(new Vector2(500, 200), merged.ById[5].Pixel) < 0.5f);
        Assert.Equal(first.ById[1], merged.ById[1]);
        Assert.Equal(2, merged.DriftPixels);
        Assert.Same(first.ById, StopCaptureService.Merge(first, Seen((7, 1, 1)), 4).ById); // nothing in common: the first alone
    }

    [Fact]
    public void An_led_seen_far_from_both_its_string_neighbours_is_left_out_as_a_reflection()
    {
        var leds = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "x", "A", 15, ColorFormat.Rgb), new DeviceInfo("b", "virtual", "y", "B", 15, ColorFormat.Rgb)]).Leds;
        // Two strings in rows 10 px apart per LED, the second row far below the first: 14 is not 15's neighbour.
        var seen = Enumerable.Range(0, 30).ToDictionary(i => i, i => new Observation(new Vector2(20 + i % 15 * 10, i < 15 ? 50 : 300), 1));
        seen[6] = seen[6] with { Pixel = new Vector2(500, 200) }; // far from 5 and 7
        seen.Remove(21);
        seen[20] = seen[20] with { Pixel = new Vector2(600, 20) }; // far from 19; 21 was not seen, so it could be either

        var kept = StopCaptureService.DropChainOutliers(seen, leds, 3);

        Assert.Equal(Enumerable.Range(0, 30).Except([6, 19, 20, 21]), kept.Keys.Order());
        Assert.Same(seen, StopCaptureService.DropChainOutliers(seen, leds, 100));
    }

    [Fact]
    public void A_quarter_turn_moves_the_top_left_pixel_to_the_top_right()
    {
        var image = new GrayImage(3, 2, [1, 2, 3, 4, 5, 6]);

        var r90 = FrameOps.Rotate(image, 90);
        Assert.Equal((2, 3), (r90.Width, r90.Height));
        Assert.Equal<byte>([4, 1, 5, 2, 6, 3], r90.Pixels);
        Assert.Equal<byte>([6, 5, 4, 3, 2, 1], FrameOps.Rotate(image, 180).Pixels);
        Assert.Equal<byte>([3, 6, 2, 5, 1, 4], FrameOps.Rotate(image, 270).Pixels);
        Assert.Equal(r90.Pixels, FrameOps.Rotate(image, -270).Pixels);
        Assert.Same(image, FrameOps.Rotate(image, 0));
        Assert.Equal(image.Pixels, FrameOps.Rotate(FrameOps.Rotate(r90, 180), 90).Pixels);
        Assert.Throws<ArgumentException>(() => FrameOps.Rotate(image, 45));
    }

    [Fact]
    public void A_plane_with_row_padding_gives_the_picture_without_it()
    {
        // 3 x 2, rows 5 bytes apart, the last row without its padding (as Android delivers the Y plane)
        Assert.Equal<byte>([1, 2, 3, 4, 5, 6], FrameOps.FromPlane([1, 2, 3, 99, 99, 4, 5, 6], 3, 2, rowStride: 5).Pixels);
        // every second byte, as in an interleaved plane
        Assert.Equal<byte>([1, 2, 3, 4], FrameOps.FromPlane([1, 99, 2, 99, 99, 99, 3, 99, 4], 2, 2, rowStride: 6, pixelStride: 2).Pixels);
    }

    [Theory] // typical phone: back sensor 90, front sensor 270
    [InlineData(90, 0, false, 90)]    // portrait
    [InlineData(90, 90, false, 0)]    // landscape, top to the left
    [InlineData(90, 270, false, 180)] // landscape, top to the right
    [InlineData(270, 0, true, 270)]
    [InlineData(270, 90, true, 0)]
    [InlineData(0, 180, false, 180)]
    public void Upright_rotation_follows_sensor_and_display(int sensor, int display, bool front, int expected) =>
        Assert.Equal(expected, FrameOps.UprightRotation(sensor, display, front));
}

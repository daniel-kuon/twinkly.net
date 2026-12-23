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
    public async Task A_stop_whose_send_hangs_still_ends_on_cancel_and_does_not_switch_off_over_it()
    {
        var gate = new TaskCompletionSource();
        var hung = new Troubled(_device) { SendGate = gate.Task };
        var said = new List<string>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var stop = new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1] }.CaptureAsync(_inst,
            new Dictionary<string, ILightDevice> { ["dev"] = hung }, new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes),
            s => { lock (said) said.Add(s); }, cancel.Token);
        await hung.Hung.WaitAsync(TestContext.Current.CancellationToken);
        cancel.Cancel();

        // Real time: the router waits twice DeviceOutput.StopGrace for the send.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
        Assert.Equal(0, Volatile.Read(ref hung.OffCalls)); // not while it is inside the send
        lock (said) Assert.Contains(said, s => s.Contains("may still be on"));
        gate.SetResult();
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
    private sealed class Disturbed(FakeCameraSource inner, bool lightsChange, Func<bool>? stuck = null) : ICameraSource
    {
        private int _n;
        public int Frames => _n;
        public int Locks, Unlocks;
        public async Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
        {
            var frame = await inner.NextFrameAsync(ct);
            if ((!lightsChange && _n >= 4) || stuck?.Invoke() == true) return _still!; // after the two reference pictures the lights seem stuck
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
        public bool LockExposureAndWhiteBalance() => ++Locks > 0;
        public void UnlockExposureAndWhiteBalance() => Unlocks++;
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
    public async Task A_camera_that_never_shows_the_change_gets_each_pattern_twice_and_the_stop_is_to_be_retaken()
    {
        var camera = new Disturbed(new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes), lightsChange: false);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var stop = await Capture(camera, new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1], MaxHold = TimeSpan.FromMilliseconds(20) }, ct: TestContext.Current.CancellationToken);

        Assert.Empty(stop.Observations.ById);
        Assert.Equal(Codes.Bits + 1, stop.UnseenChanges); // every pattern and the last all-on
        Assert.True(stop.Retake);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(2 * 20 * (Codes.Bits + 1)));
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task A_pattern_the_camera_did_not_show_is_sent_once_more_and_then_counts()
    {
        // The camera shows nothing new while the device is on its 5th frame (the third pattern), as if that frame was lost.
        var camera = new Disturbed(new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes), lightsChange: true,
            stuck: () => _device.SentFrames.Count == 5);

        var stop = await Capture(camera, new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1], MaxHold = TimeSpan.FromMilliseconds(20) }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(Codes.Bits + 3 + 2, _device.SentFrames.Count); // dark and the pattern again
        Assert.Equal(_device.SentFrames[4], _device.SentFrames[6]);
        Assert.Equal(0, stop.UnseenChanges);
        Assert.False(stop.Retake);
        Assert.Equal(Leds, stop.Observations.ById.Count);
    }

    /// <summary>A camera that lags: it shows every frame the device was sent, in order, each for two pictures; one
    /// frame (<paramref name="lost"/>) never reaches the lights at all.</summary>
    private sealed class Lagging(VirtualDevice real, int lost) : ICameraSource
    {
        private readonly VirtualDevice _shown = new("dev", Leds);
        private FakeCameraSource? _inner;
        private int _next, _more;
        public async Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
        {
            _inner ??= new FakeCameraSource(_shown, FakeCameraSource.WallFrames(Leds, Codes), Codes);
            if (_more > 0) _more--;
            else if (_next < real.SentFrames.Count)
            {
                int k = _next++;
                if (k != lost)
                {
                    await _shown.SendFrameAsync(real.SentFrames[k], ct);
                    _more = 1;
                }
            }
            return await _inner.NextFrameAsync(ct);
        }
        public IReadOnlyList<string> ListCameras() => ["Lagging"];
        public Task StartAsync(int cameraIndex, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public bool IsRunning => true;
        public (int Min, int Max)? ExposureRange => null;
        public bool SetExposure(int? value) => false;
        public bool LockExposureAndWhiteBalance() => false;
        public int Orientation => 0;
        public event Action<GrayImage>? FrameArrived { add { } remove { } }
    }

    [Fact]
    public async Task The_dark_before_a_pattern_is_sent_again_is_not_taken_for_the_pattern_by_a_camera_that_lags()
    {
        // The third pattern (the device's 5th frame) is lost. It is sent again by way of dark, and the camera still
        // shows that dark when the pattern is already out.
        var stop = await Capture(new Lagging(_device, lost: 4),
            new StopCaptureService { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero, PassGains = [1], MaxHold = TimeSpan.FromMilliseconds(20) }, ct: TestContext.Current.CancellationToken);

        Assert.Equal(0, stop.UnseenChanges);
        Assert.Equal(Leds, stop.Observations.ById.Count);
        Assert.All(stop.Observations.ById.Values, o => Assert.Equal(1, o.Quality)); // every code read without correction
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_camera_is_unlocked_when_the_stop_ends_also_when_it_is_cancelled(bool cancelled)
    {
        using var cancel = new CancellationTokenSource();
        var camera = new Disturbed(new FakeCameraSource(_device, FakeCameraSource.WallFrames(Leds, Codes), Codes), lightsChange: true);

        var run = Capture(camera, progress: s => { if (cancelled && s.StartsWith("Capturing 5/")) cancel.Cancel(); }, ct: cancel.Token);
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else await run;

        Assert.Equal((1, 1), (camera.Locks, camera.Unlocks));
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

    /// <summary>LEDs on a line, 20 px apart; b's camera is shifted and turned a little against a's.</summary>
    private static Vector2 OnLine(int id) => new(40 + 20 * id, 200 + 3 * (id % 4));
    private static readonly Similarity2D Moved = new(1.02f, 0.03f, new Vector2(10, -5));
    private static StopObservations Line(IEnumerable<int> ids, bool moved = false) => new(640, 480,
        ids.ToDictionary(id => id, id => new Observation(moved ? Moved.Inverse().Apply(OnLine(id)) : OnLine(id), 1)), 0);
    private static StopObservations With(StopObservations s, int id, Observation? o)
    {
        var byId = s.ById.ToDictionary();
        if (o == null) byId.Remove(id);
        else byId[id] = o;
        return s with { ById = byId };
    }

    [Fact]
    public void A_second_pass_adds_leds_that_fit_between_their_string_neighbours_in_the_first_ones_picture()
    {
        var first = Line(Enumerable.Range(0, 30).Except([10, 20, 21, 29]));
        var second = Line(Enumerable.Range(1, 29), moved: true) with { DriftPixels = 2 };

        var merged = StopCaptureService.Merge(first, second, 4);

        Assert.Equal(Enumerable.Range(0, 29), merged.ById.Keys.Order()); // 29, the last seen, has no neighbour on its far side known
        Assert.All([10, 20, 21], id => Assert.True(Vector2.Distance(OnLine(id), merged.ById[id].Pixel) < 0.5f));
        Assert.Equal(first.ById[1], merged.ById[1]);
        Assert.Equal(2, merged.DriftPixels);
    }

    [Fact]
    public void A_second_pass_does_not_add_what_it_corrected_what_is_off_the_string_or_what_has_a_neighbour_missing()
    {
        var first = Line(Enumerable.Range(0, 30).Except([10, 15, 20, 21]));
        var second = Line(Enumerable.Range(0, 30).Except([21]), moved: true);
        second = With(second, 10, second.ById[10] with { Quality = 0.5f });                           // one bit corrected
        second = With(second, 15, second.ById[15] with { Pixel = second.ById[15].Pixel + new Vector2(0, 60) }); // a reflection below the string
        // 20: its neighbour 21 was seen by neither

        var merged = StopCaptureService.Merge(first, second, 4);

        Assert.Equal(first.ById.Keys.Order(), merged.ById.Keys.Order());
    }

    [Fact]
    public void Leds_the_passes_see_in_different_places_are_left_out_and_so_are_two_leds_the_passes_put_in_one_place()
    {
        // A string that doubles back: 12 lies 6 px beside 8. The first pass missed 12; the second read 12 where 8 is.
        Vector2 At(int id) => id == 12 ? OnLine(8) + new Vector2(0, 6) : OnLine(id);
        var first = Line(Enumerable.Range(0, 30).Except([12]));
        first = With(With(first, 11, new Observation(At(12) + new Vector2(-14, 0), 1)), 13, new Observation(At(12) + new Vector2(14, 0), 1));
        var second = Line(Enumerable.Range(0, 30), moved: true);
        second = With(second, 11, new Observation(Moved.Inverse().Apply(first.ById[11].Pixel), 1));
        second = With(second, 13, new Observation(Moved.Inverse().Apply(first.ById[13].Pixel), 1));
        second = With(second, 12, new Observation(Moved.Inverse().Apply(OnLine(8) + new Vector2(1, 1)), 1));
        second = With(second, 5, second.ById[5] with { Pixel = second.ById[5].Pixel + new Vector2(0, 40) });

        var merged = StopCaptureService.Merge(first, second, 4);

        Assert.Equal(Enumerable.Range(0, 30).Except([5, 8, 12]), merged.ById.Keys.Order());
    }

    [Fact]
    public void A_second_pass_that_does_not_lie_over_the_first_is_not_used()
    {
        var first = Line(Enumerable.Range(0, 20));
        var second = Line(Enumerable.Range(0, 30), moved: true);
        foreach (int id in Enumerable.Range(0, 20).Where(i => i % 4 == 0)) // a quarter of the common LEDs elsewhere: under 80 % agree
            second = With(second, id, second.ById[id] with { Pixel = second.ById[id].Pixel + new Vector2(0, 30 + id) });

        Assert.Same(first.ById, StopCaptureService.Merge(first, second, 4).ById);
        Assert.Same(first.ById, StopCaptureService.Merge(first, Line([40, 41]), 4).ById); // nothing in common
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

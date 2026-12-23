### Task 17: Solid-color output path, frame cost model, frame limiter, FPS probe (Core + Twinkly)

Spec: "Additions, round 3" → "Fast output for uniform frames", "Frame-rate test tool and frame limiter".

**Produces (Core):**
```csharp
public interface ISolidColorOutput { Task SetSolidColorAsync(Rgb color, CancellationToken ct = default); }  // implemented by TwinklyDevice, VirtualDevice
public enum OutputMode { Auto, FramesOnly }
public sealed record FrameCostModel(double BaseMs, double PerChangedLedMs, double SolidColorMs, double ModeSwitchMs) {
  public static readonly FrameCostModel Unlimited;                     // all zero
  public double FrameMs(int changedLeds);                              // BaseMs + PerChangedLedMs * changed
  public static FrameCostModel Fit(IReadOnlyList<(int ChangedLeds, double MaxGoodFps)> frameSamples, double? solidMaxGoodFps, double modeSwitchMs = 0); } // least squares on ms = 1000/fps; clamp >= 0
// DeviceInfo gains optional trailing params: FrameCostModel? Timing = null, OutputMode Output = OutputMode.Auto  (old JSON loads)
public sealed class DeviceOutput : IAsyncDisposable {  // one per device; used by FrameRouter
  public DeviceOutput(ILightDevice device, FrameCostModel model, OutputMode mode, TimeProvider? time = null);
  public void Submit(ReadOnlySpan<Rgb> frame);   // never blocks; latest frame wins
  public int FramesSent { get; } public int FramesDropped { get; } public int SolidColorSends { get; } }
// FrameRouter: route through DeviceOutput per device (uses DeviceInfo.Timing/Output); SendAsync keeps its signature (submit + return when queued)
public static class FrameRateProbe {   // pure test-sequence generator for the visual test tool
  public static IReadOnlyList<Rgb[]> FrameSequence(int pixelCount, double changeFraction, int frames, int seed); // alternating patterns where exactly round(fraction*pixelCount) LEDs change between consecutive frames; easy to judge visually (e.g. moving blocks of solid colors)
  public static IReadOnlyList<Rgb> SolidSequence(int frames); }  // alternating full white/black
```
Limiter rules: changed = LEDs whose ENCODED bytes differ from the last frame actually sent to that device. A frame may be sent once `FrameMs(changed)` (or SolidColorMs / + ModeSwitchMs when switching paths) has elapsed since the previous send started; until then, newer submits replace the pending frame. Uniform frame (all LEDs of the device equal) + mode Auto + device implements ISolidColorOutput → solid path; stay on it while uniform; switching back to real-time pays ModeSwitchMs. Unchanged frame (0 changed) is not resent (but keep-alive: resend at least every 1 s in real-time mode).
Use `TimeProvider` (System, .NET 8+) so tests use a fake clock (Microsoft.Extensions.TimeProvider.Testing `FakeTimeProvider` is fine as a test dependency).

**Twinkly:** implement ISolidColorOutput: enter color mode once, POST `led/color` (RGB devices: red/green/blue; RGBW: + white; AWW: amber/warm/cold per old client `SetAwwColorRequest` in Twinkly.Net/ reference — byte mapping via ColorEncoder); switching to real-time re-enters rt mode (existing code). Also: guard NaN/∞ fps in UploadMovieAsync (ArgumentOutOfRangeException); document that Capabilities.MaxFps is the gestalt measured rate (fractional) and uploads need whole fps.

**Tests:** FrameCostModel.Fit recovers Base/PerChanged from synthetic samples (±2 %); limiter with fake clock: 400-LED device, model Base 10 ms + 0.1 ms/LED → full-change frames at 60 Hz submitted for 1 s → ~20 sent, rest dropped, last sent = last submitted; small-change frames pass at a higher rate; uniform frames use solid path; switching back pays ModeSwitchMs; FramesOnly never uses solid; unchanged frames not resent but keep-alive at 1 s; FrameRouter with two VirtualDevices routes per device; Twinkly fake-handler: SetSolidColorAsync posts mode color once then led/color with the right body for AWW; FrameRateProbe changes exactly the requested number of LEDs per step. NO hardware test that lights the string (user is not watching); a hardware test may exist but must be env-gated by `LIGHTSHOW_TWINKLY_VISUAL=1` in addition to the IP.
Commit: `feat: solid-color output, frame cost model and limiter, fps probe`.
- Task 17 also: Twinkly movie list — fall back to the numeric id when unique_id is missing.

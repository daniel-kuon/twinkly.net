# LightShow Libraries Implementation Plan (Plan 1 of 2)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the four UI-free libraries — device-neutral core, Twinkly driver, scanning/reconstruction, effects engine with music analysis — fully tested, so Plan 2 (the Avalonia app) only wires UI to them.

**Architecture:** `LightShow.Core` holds the shared model (colors, installation, LED refs) and the `ILightDevice` abstraction. `LightShow.Twinkly` implements it. `LightShow.Scanning` turns captured gray frames into 3D LED positions (code decoding, shake alignment, multi-view bundle adjustment, assessment, verification). `LightShow.Effects` renders layered effects/timelines/groups into RGB frames from LED geometry and music features. Each library has its own xUnit test project so tasks in different libraries can run in parallel.

**Tech Stack:** .NET 10 (`net10.0`), C# latest, System.Text.Json, System.Numerics, MathNet.Numerics (linear algebra + FFT), Microsoft.Extensions.Logging.Abstractions, xUnit v3.

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md`

## Global Constraints

- Target `net10.0`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
- No native/vision libraries (no OpenCV, Emgu). Only MathNet.Numerics for math.
- Libraries contain no UI and no platform-specific code; everything runs on Windows, Linux, Android.
- Effects never see device byte formats; frames at the device boundary are linear `Rgb` floats 0..1.
- LEDs are referenced by `LedRef(DeviceId, LocalIndex)` or 3D position, never by a global index in persisted data.
- Coordinates: meters, +Y up, origin at tree base center, scaled from user tree height (default 2.0 m). Wall mode: z = 0.
- Old `Twinkly.Net/` folder is reference only — never modified.
- Real test device on the LAN: `TWS400GOP2`, 400 LEDs, `led_profile` AWW, `bytes_per_led` 3, fw 2.11.0, `frame_rate` ~15, `movie_capacity` 3382. Hardware tests run only when env var `LIGHTSHOW_TWINKLY_IP` is set, otherwise skip.
- Commit after each task with only that task's folders staged (`git add src/<Project> src/<Project>.Tests`); if `index.lock` exists, wait 2 s and retry. Commit messages end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

1. **Shaky frames / blown-out LEDs during a stop:** decoder must reject, not mis-ID. Never assign a wrong LED ID — a dropped LED is fine, a swapped one silently corrupts the tree. Test in Task 6 (2-bit-error and merged-blob cases must decode to `null`).
2. **Degenerate stop sets:** all stops from nearly the same spot, or a stop sharing < 8 LEDs with others. Solve must return a clear failure / drop the stop, not NaN positions. Test in Task 7.
3. **Firmware without a known protocol profile:** unknown version string must fall back to the newest known profile and log, not throw. Test in Task 3.
4. **Seeking backwards / jumping on the timeline with stateful modifiers:** output at time t must equal a straight play to t. Test in Task 11.
5. **Silent or very short music file (< 2 s), or no beats:** analyzer returns zeros/empty beats, tempo 0, no exceptions or NaN. Test in Task 12.

---

### Task 1: Solution scaffold + Core model

**Files:**
- Create: `src/LightShow.slnx`, `src/Directory.Build.props` (shared props from Global Constraints)
- Create projects (classlib + xunit v3 test each): `src/LightShow.Core`, `src/LightShow.Twinkly`, `src/LightShow.Scanning`, `src/LightShow.Effects`, and `src/LightShow.Core.Tests`, `src/LightShow.Twinkly.Tests`, `src/LightShow.Scanning.Tests`, `src/LightShow.Effects.Tests` — all registered in the slnx now, so later tasks never touch the slnx. Twinkly/Scanning/Effects reference Core; Scanning and Effects reference MathNet.Numerics.
- Create in Core: `Rgb.cs`, `ColorFormat.cs`, `ColorEncoder.cs`, `ILightDevice.cs`, `IDeviceDiscovery.cs`, `Installation.cs`, `InstallationStore.cs`, `FrameRouter.cs`, `VirtualDevice.cs`
- Test: `src/LightShow.Core.Tests/*Tests.cs`

**Interfaces (Produces):**
```csharp
public readonly record struct Rgb(float R, float G, float B) {
  public static Rgb FromHsv(float h /*0..1*/, float s, float v);
  public static Rgb operator +(Rgb a, Rgb b); public static Rgb operator *(Rgb a, float k);
  public static Rgb Lerp(Rgb a, Rgb b, float t); public Rgb Clamp01(); public static readonly Rgb Black, White; }
public enum ColorFormat { Rgb, Rgbw, Aww }
public static class ColorEncoder {  // bytes in device order; per-LED byte order constants live here
  public static int BytesPerLed(ColorFormat f);
  public static void Encode(ReadOnlySpan<Rgb> src, ColorFormat f, Span<byte> dst); }
public sealed record DeviceCapabilities(bool Realtime, bool MovieUpload, int MovieCapacityFrames, double MaxFps);
public interface ILightDevice : IAsyncDisposable {
  string Id { get; } string Name { get; } int PixelCount { get; } ColorFormat ColorFormat { get; }
  DeviceCapabilities Capabilities { get; }
  Task ConnectAsync(CancellationToken ct = default);
  Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default);
  Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default);
  Task PlayMovieAsync(CancellationToken ct = default);
  Task SetOffAsync(CancellationToken ct = default); }
public sealed record DiscoveredDevice(string Driver, string Address, string Name);
public interface IDeviceDiscovery { IAsyncEnumerable<DiscoveredDevice> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default); }
public readonly record struct LedRef(string DeviceId, int LocalIndex);
public enum LedStatus { Measured, Uncertain, Interpolated, Manual }
public sealed class Led { public LedRef Ref; public Vector3 Position; public LedStatus Status; public float Confidence; public int Observations; }
public enum ScanMode { Tree3D, Wall2D }
public sealed record DeviceInfo(string Id, string Driver, string Address, string Name, int PixelCount, ColorFormat Format);
public sealed class Installation { public List<DeviceInfo> Devices; public List<Led> Leds /* chain order: device by device, local index ascending */;
  public ScanMode Mode; public float Height = 2.0f; public static Installation CreateUnscanned(IEnumerable<DeviceInfo> devices); }
public static class InstallationStore { public static void Save(Installation i, string path); public static Installation Load(string path); }
public sealed class FrameRouter { public FrameRouter(Installation inst, IReadOnlyDictionary<string, ILightDevice> devices);
  public Task SendAsync(ReadOnlyMemory<Rgb> frame /* indexed like inst.Leds */, CancellationToken ct = default); }
public sealed class VirtualDevice(string id, int pixelCount, ColorFormat format = ColorFormat.Rgb) : ILightDevice {
  public List<Rgb[]> SentFrames { get; } public IReadOnlyList<Rgb[]>? UploadedMovie { get; } }
```

- [ ] **Step 1: Scaffold** solution, props, 8 projects, references. Run `dotnet build src/LightShow.slnx` → Build succeeded.
- [ ] **Step 2: Write failing tests**
  - `Rgb_FromHsv_PrimaryHues`: h=0 → (1,0,0); h=1/3 → (0,1,0); h=2/3 → (0,0,1) (tolerance 1e-4).
  - `Encode_Rgb_ScalesTo255`: (1,0.5,0) → [255,128,0] (round half away from zero).
  - `Encode_Rgbw_ExtractsWhite`: (1,1,1) → white byte 255, RGB bytes 0; (1,0,0) → white 0.
  - `Encode_Aww`: white (1,1,1) → amber 0, warm>0, cold>0; orange (1,0.4,0) → amber dominant, cold 0; blue (0,0,1) → cold dominant, amber 0; black → all 0. Luminance-ish preserved: sum of AWW bytes for (0.5,0.5,0.5) within 40–60 % of sum for (1,1,1).
  - `Installation_RoundTrip`: save/load preserves devices, LED refs, positions, status, mode, height.
  - `FrameRouter_SplitsByDevice`: two VirtualDevices (3 + 2 pixels); global frame of 5 colors → device A gets first 3, B gets last 2, in LocalIndex order even when `Leds` are listed interleaved.
- [ ] **Step 3: Run** `dotnet test src/LightShow.Core.Tests` → FAIL (types missing).
- [ ] **Step 4: Implement.** Byte orders: RGB = R,G,B; RGBW = W,R,G,B; AWW channel order is a named constant `AwwOrder` initially `{Amber, Warm, Cold}` — Task 3's hardware check confirms/corrects it. AWW mapping (pick any formula meeting the tests): white = min-based neutral part split warm/cold by blue-vs-red balance, remaining red/orange → amber, remaining blue → cold.
- [ ] **Step 5: Run** tests → PASS. **Commit** `feat(core): solution scaffold and core model`.

---

### Task 2: Twinkly protocol encoding (pure)

**Files:** Create `src/LightShow.Twinkly/TwinklyProtocol.cs`, `TwinklyUdp.cs`; Test `src/LightShow.Twinkly.Tests/ProtocolTests.cs`

**Interfaces (Produces):**
```csharp
public sealed record ProtocolProfile(int RealtimeUdpVersion /*1,2,3*/, bool NewMovieApi);
public static class TwinklyProtocol { public static ProtocolProfile ForFirmware(string version); }
public static class TwinklyUdp { public static IReadOnlyList<byte[]> BuildPackets(int version, ReadOnlySpan<byte> token8, ReadOnlySpan<byte> frameBytes, int ledCount); }
```
Cut-offs and packet layouts from xled-docs (https://xled-docs.readthedocs.io — "Real time LED operating mode" and "Movies" pages). Known anchor: fw 2.11.0 → v3 + new movie API (existing `Twinkly.Net/Twinkly.Net/TwinklyClient.cs` sends v3: `[3, token(8), 0, 0, fragmentIndex, ≤900 data bytes]`).

- [ ] **Step 1: Failing tests:** `ForFirmware("2.11.0")` → (3, true); an old 1.x version → v1 profile; `ForFirmware("99.0.0")` and `ForFirmware("garbage")` → newest profile, no throw. `BuildPackets(3, token, 1200 bytes, 400)` → 2 packets, headers `[3, token…, 0, 0, 0]` and `[…, 1]`, payload 900 + 300. v1 packet: `[1, token…, ledCount]` + data, single packet. v2 packet layout per xled-docs.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** → PASS. **Step 5: Commit** `feat(twinkly): protocol profiles and UDP packets`.

---

### Task 3: TwinklyDevice + discovery + hardware smoke test

**Files:** Create `src/LightShow.Twinkly/TwinklyDevice.cs`, `TwinklyApi.cs` (HTTP DTOs/calls ported from old `TwinklyClient*.cs`, only what's used), `TwinklyDiscovery.cs`; Tests `src/LightShow.Twinkly.Tests/TwinklyDeviceTests.cs`, `HardwareTests.cs`

**Interfaces:**
- Consumes: Task 1 `ILightDevice`, `ColorEncoder`; Task 2 `TwinklyProtocol`, `TwinklyUdp`.
- Produces: `public sealed class TwinklyDevice(string address, HttpClient http, ILogger<TwinklyDevice>? log = null) : ILightDevice` (Id = MAC from gestalt; `ColorFormat` from `led_profile`; `Capabilities.MovieCapacityFrames` from `movie_capacity`, `MaxFps` from `frame_rate`; `MinFrameInterval` settable property). `public sealed class TwinklyDiscovery : IDeviceDiscovery` (UDP broadcast port 5555 per xled-docs, Driver = "twinkly").
- Behavior: login/verify challenge as in old client; on 401 re-auth once; `SendFrameAsync` enters RT mode once, encodes via `ColorEncoder`, sends UDP to port 7777 respecting `MinFrameInterval`; `UploadMovieAsync` uses new or legacy movie API per profile and throws `InvalidOperationException` if `frames.Count > MovieCapacityFrames`.

- [ ] **Step 1: Failing tests** using a fake `HttpMessageHandler` that serves recorded JSON (gestalt above, fw 2.11.0, login/verify): `Connect_ReadsGestalt` (PixelCount 400, Aww, capacity 3382, Id = "44:17:93:da:eb:bd"); `Connect_Reauthenticates_On401`; `UploadMovie_TooManyFrames_Throws`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** → PASS.
- [ ] **Step 5: Hardware tests** (skip unless `LIGHTSHOW_TWINKLY_IP` set): `Hardware_Connect`; `Hardware_SendFrames` (2 s red/white alternating); `Hardware_Discovery_FindsDevice`. Run with `LIGHTSHOW_TWINKLY_IP=192.168.178.63` and **ask the human to confirm visually** which channel lights when sending pure amber / warm / cold bytes one at a time; fix `ColorEncoder.AwwOrder` if wrong.
- [ ] **Step 6: Commit** `feat(twinkly): device driver and discovery`.

---

### Task 4: Synthetic tree + camera simulator (test support)

**Files:** Create `src/LightShow.Scanning/Simulation/SyntheticTree.cs`, `SyntheticCamera.cs` (in the library so the app can use them for demo mode); Test `src/LightShow.Scanning.Tests/SimulationTests.cs`

**Interfaces (Produces):**
```csharp
public sealed record SyntheticTree(Vector3[] Positions, Vector3[] OutwardNormals) {
  public static SyntheticTree Cone(int leds = 400, float height = 2f, float baseRadius = 0.6f, int turns = 12, int seed = 1); } // spiral + ±3 cm jitter
public sealed record SimCamera(Quaternion Rotation, Vector3 Position, double Focal, int Width, int Height) {
  public Vector2? Project(Vector3 world);  // null if behind
  public static IReadOnlyList<SimCamera> Ring(int count, float radius = 2.5f, float heightMin = 0.9f, float heightMax = 1.5f, double focal = 1000, int w = 1280, int h = 720, int seed = 1); } // looking at tree center
public static class SyntheticObservations {
  public static StopObservations Observe(SyntheticTree tree, SimCamera cam, double noisePx, int seed); } // occluded if dot(normal, dirToCam) < -0.2
public static class SyntheticFrames { // gray images for decoder tests
  public static StopCapture Render(SyntheticTree tree, SimCamera cam, CodeBook codes, double shakePx, double shakeDeg, int seed); }
```
Consumes `GrayImage`, `StopCapture`, `StopObservations`, `CodeBook` from Task 5 (Scanning track order: 5 → 4 → 6 → 7 → 8).

- [ ] **Step 1: Failing tests:** `Cone_HasRequestedCount_AndHeight` (400 points, y in [0,2]); `Ring_CamerasSeeTreeCenter` (projection of (0,1,0) within 5 px of image center); `Observe_OccludesBackSide` (each stop sees 35–75 % of LEDs).
- [ ] **Steps 2–4:** run fail → implement → pass. **Step 5: Commit** `test(scanning): synthetic tree and cameras`.

---

### Task 5: Code book

**Files:** Create `src/LightShow.Scanning/CodeBook.cs`, `GrayImage.cs`, `StopTypes.cs`; Test `CodeBookTests.cs`

**Interfaces (Produces):**
```csharp
public sealed class GrayImage(int width, int height, byte[] pixels) { public int Width, Height; public byte[] Pixels; public byte this[int x, int y] { get; } }
public sealed record StopCapture(GrayImage AllOnStart, GrayImage AllOff, IReadOnlyList<GrayImage> PatternFrames, GrayImage AllOnEnd);
public sealed record Observation(Vector2 Pixel, float Quality);
public sealed record StopObservations(int Width, int Height, IReadOnlyDictionary<int, Observation> ById, float DriftPixels);
public sealed class CodeBook {
  public static CodeBook Create(int ledCount);
  public int Bits { get; } public int Count { get; }
  public bool IsOn(int ledId, int bit);
  public bool[] PatternFrame(int bit);          // which LEDs are lit in pattern frame `bit`
  public int? Decode(ReadOnlySpan<bool> bits); } // nearest code if distance ≤ 1, else null
```
Construction: smallest `L` (starting at ceil(log2 N)+2) for which a greedy lexicographic search finds N codes with pairwise Hamming distance ≥ 4 and weight in [⌈0.35L⌉, ⌊0.65L⌋].

- [ ] **Step 1: Failing tests:** for N in {50, 400, 1000}: Count == N, pairwise distance ≥ 4, weights in range, `Bits ≤ 18` for 1000; `Decode` of exact code → id; one flipped bit → id; two flipped bits → null; all-zero → null.
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(scanning): code book`.

---

### Task 6: Per-stop decoding (blobs, shake alignment, decode)

**Files:** Create `src/LightShow.Scanning/BlobDetector.cs`, `FrameAligner.cs`, `StopDecoder.cs`; Test `StopDecoderTests.cs`

**Interfaces (Produces):**
```csharp
public sealed record Blob(Vector2 Center, float Area, float Peak);
public sealed record BlobOptions(byte MinDelta = 40, int MinArea = 2, int MaxArea = 2000);
public static class BlobDetector { public static IReadOnlyList<Blob> Detect(GrayImage lit, GrayImage dark, BlobOptions? o = null); } // threshold (lit - dark), connected components, intensity-weighted centers
public readonly record struct Similarity2D(float Scale, float Rotation, Vector2 Translation) { public Vector2 Apply(Vector2 p); public Similarity2D Inverse(); public static readonly Similarity2D Identity; }
public static class FrameAligner { public static Similarity2D? Align(IReadOnlyList<Vector2> reference, IReadOnlyList<Vector2> moving, float inlierPx = 3); } // RANSAC on 2-point samples, nearest-neighbor inliers, least-squares refit
public static class StopDecoder { public static StopObservations Decode(StopCapture c, CodeBook codes); }
```
Decode: reference blobs from AllOnStart vs AllOff; each pattern frame → blobs → `Align` to reference (fallback: identity if < 6 blobs) → reference blob is "on" if an aligned blob lies within 3 px; bit vector → `CodeBook.Decode`; drop duplicates (two blobs decoding to the same id → drop both). `DriftPixels` = alignment translation magnitude between AllOnStart and AllOnEnd.

- [ ] **Step 1: Failing tests** (frames from Task 4 `SyntheticFrames.Render`): `Decode_NoShake_AllVisibleDecoded` (≥ 98 % of visible LEDs, 0 wrong ids, pixel error < 0.5 px); `Decode_Shake8px1deg_NoWrongIds` (≥ 95 % decoded, **0 wrong ids**); `Decode_MergedBlobs_Rejected` (two LEDs 1 px apart → neither returned or correct, never a third id); `Decode_ReportsDrift` (end frame shifted 20 px → DriftPixels ≈ 20 ± 1).
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(scanning): stop decoding with shake alignment`.

---

### Task 7: Multi-view reconstruction + 2D mode

**Files:** Create `src/LightShow.Scanning/Reconstruction/{Geometry.cs, EssentialPose.cs, Triangulation.cs, Pnp.cs, BundleAdjuster.cs, Reconstructor.cs}`; Test `ReconstructionTests.cs`

**Interfaces (Produces):**
```csharp
public sealed record ReconstructionOptions(double InitialFovDegrees = 65, float TreeHeight = 2.0f);
public sealed record CameraPose(Quaternion Rotation, Vector3 Position);
public sealed record PointEstimate(Vector3 Position, int Observations, double ResidualPx, double MaxTriangulationAngleDeg);
public sealed record ReconstructionResult(bool Success, string? Error, IReadOnlyDictionary<int, PointEstimate> Points,
  IReadOnlyList<CameraPose?> Cameras /* null = stop dropped */, double FocalPixels, double RmsReprojectionError);
public static class Reconstructor {
  public static ReconstructionResult Solve(IReadOnlyList<StopObservations> stops, ReconstructionOptions o);
  public static ReconstructionResult Solve2D(StopObservations stop, float wallWidth); }
```
Pipeline: normalize pixels by principal point (image center); initial focal from FOV; pick pair with most shared ids and median parallax > 3°; normalized 8-point + RANSAC → essential → 4-way decomposition by cheirality; triangulate (DLT); add stops by PnP (DLT + LM refine; drop stops sharing < 8 triangulated ids); bundle adjust all poses + points + shared focal (+ k1) with Levenberg–Marquardt, Huber loss, Schur complement over points (3×3 point blocks); re-triangulate points seen by ≥ 2 cameras. Normalize frame: up = −mean(camera image-Y axis in world); origin = (centroid.x, minY, centroid.z); scale so maxY − minY = TreeHeight.

- [ ] **Step 1: Failing tests** (Task 4 simulator, 400-LED cone, 8 ring cameras, noise 0.5 px): `Solve_RecoversTree` — after similarity Procrustes alignment to ground truth: median error < 1 cm, 95th percentile < 3 cm; focal within 5 % of 1000 starting from FOV guess 60°; all 8 cameras posed. `Solve_UpAxisIsY` (without Procrustes rotation: tree axis within 5° of +Y, base at y≈0). `Solve_DegenerateStops_FailsCleanly` (8 cameras at the same position ± 1 cm → `Success == false` with Error, no NaN anywhere). `Solve_DropsWeakStop` (one stop seeing 5 LEDs → that camera null, others fine). `Solve2D_ScalesToWidth` (front camera on flat grid → x extent == wallWidth ± 1 %, all z == 0).
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement** file by file (Geometry helpers → EssentialPose → Triangulation → Pnp → BundleAdjuster → Reconstructor), running tests as they come green. **Step 4:** all PASS in < 30 s.
- [ ] **Step 5: Commit** `feat(scanning): multi-view reconstruction and 2D mode`.

---

### Task 8: LED assessment + verification stop

**Files:** Create `src/LightShow.Scanning/LedAssessor.cs`, `Verifier.cs`; Test `AssessmentTests.cs`

**Interfaces:**
- Consumes: Task 1 `Led`, `LedRef`, `LedStatus`; Task 7 `ReconstructionResult`, `Pnp`.
- Produces:
```csharp
public static class LedAssessor { public static List<Led> Assess(IReadOnlyList<LedRef> chainOrder /* scan id = index */, ReconstructionResult r); }
public sealed record VerificationIssue(LedRef Led, Vector2 Predicted, Vector2? Observed, double ErrorPx);
public static class Verifier { public static IReadOnlyList<VerificationIssue> Verify(StopObservations stop, IReadOnlyList<Led> leds, double focalPixels, double thresholdPx = 6); }
```
Rules: Measured = observations ≥ 2 and residual ≤ 2 px and angle ≥ 5°; else Uncertain; never observed → Interpolated (linear by local index between nearest measured neighbors on the same device; copy nearest at chain ends; no measured neighbor on device → device centroid). Chain outlier: distance to both chain neighbors > 3 × device median neighbor spacing → Uncertain. Confidence in [0,1], 1 only for Measured with ≥ 4 obs. Verify: PnP pose from observed ids vs known positions, report LEDs whose reprojection error > threshold or that were predicted visible-in-frame but observed far away.

- [ ] **Step 1: Failing tests:** `Assess_StatusRules` (hand-built ReconstructionResult covering each rule); `Assess_InterpolatesMissingBetweenNeighbors` (missing #5 between #4 at (0,0,0) and #6 at (0,0.2,0) → (0,0.1,0)); `Assess_FlagsChainOutlier`; `Verify_FlagsMovedLeds` (synthetic: move 5 LEDs by 15 cm, verify from a new camera → those 5 flagged, ≤ 2 false positives).
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(scanning): LED assessment and verification`.

---

### Task 9: Effects engine core (geometry, params, masks, layers, palette)

**Files:** Create `src/LightShow.Effects/{Rgba.cs, LedGeometry.cs, MusicFrame.cs, EffectContext.cs, Params.cs, Palette.cs, Masks.cs, Effect.cs, Layer.cs, Compositor.cs}`; Test `src/LightShow.Effects.Tests/EngineTests.cs`

**Interfaces (Produces):**
```csharp
public readonly record struct Rgba(float R, float G, float B, float A);
public sealed class LedGeometry { public static LedGeometry From(Installation inst);
  public int Count; public Vector3[] Position; public Vector3[] Normalized /*0..1 bbox*/; public float[] Radius /*normalized*/; public float[] Angle /*rad, -π..π*/;
  public float[] Height /*0..1*/; public LedRef[] Ref; public int[][] Neighbors /*k=6 nearest, lazily built*/; }
public enum MusicInput { Bass, Mid, Treble, Level, BeatPulse }
public sealed record MusicFrame(float Bass, float Mid, float Treble, float Level, float BeatPulse, bool Beat, bool Onset) { public static readonly MusicFrame Silent; float Get(MusicInput i); }
public sealed class EffectContext { public double Time; public double Dt; public LedGeometry Geometry; public MusicFrame Music; public int Seed; }
[JsonPolymorphic] public abstract record ParamValue { public abstract float Eval(EffectContext c, double localTime); }
public sealed record ConstantParam(float Value) : ParamValue;
public sealed record KeyframeParam(IReadOnlyList<Keyframe> Keys) : ParamValue;   // linear interpolation, clamp at ends
public sealed record Keyframe(double Time, float Value);
public sealed record MusicParam(MusicInput Input, float Min, float Max) : ParamValue; // Min + (Max-Min)*input
public sealed record Palette(string Name, Rgb[] Stops) { public Rgb Sample(float t /*wraps*/); public static IReadOnlyList<Palette> BuiltIn { get; } } // Rainbow, Fire, Ice, Christmas, Warm
[JsonPolymorphic] public abstract record Mask { public abstract float Weight(LedGeometry g, int i); }
// SliceMask(Axis Axis, float Position /*normalized*/, float Thickness), BoxMask(Vector3 Min, Vector3 Max), SphereMask(Vector3 Center, float Radius),
// HeightBandMask(float From, float To), AngleSectorMask(float FromRad, float ToRad), ChainRangeMask(string DeviceId, int From, int To)
public enum Axis { X, Y, Z }
[JsonPolymorphic] public abstract class Effect { public Dictionary<string, ParamValue> Params { get; } = new();
  public float P(string name, EffectContext c, double localTime, float fallback);
  public virtual void Reset() { }
  public abstract void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output); } // below = composite of lower layers (modifiers use it)
public enum BlendMode { Replace, Add }
public sealed class Layer { public Effect Content; public BlendMode Blend; public float Opacity = 1; public Mask? Mask; public int Priority; public bool Enabled = true; }
public static class Compositor { public static void Compose(IEnumerable<(Layer layer, double localTime)> active, EffectContext c, Span<Rgb> output); }
// ascending Priority; Replace: out = lerp(out, rgb, a*opacity*mask); Add: out += rgb*a*opacity*mask; final Clamp01
```
- [ ] **Step 1: Failing tests:** `Compose_ReplaceOverridesLowerPriority`; `Compose_AddSums_AndClamps`; `Compose_MaskLimitsLayer` (SliceMask Y 0.5 ±0.05 lights only mid LEDs); `Compose_PriorityNotListOrder`; `Keyframe_Interpolates`; `MusicParam_Maps`; `Palette_Wraps`; `Effect_JsonRoundTrip` (Layer with masked effect + params survives System.Text.Json).
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(effects): engine core`.

---

### Task 10: Effect catalog + expression effect

**Files:** Create `src/LightShow.Effects/Expressions/ExpressionCompiler.cs`, `src/LightShow.Effects/Catalog/*.cs` (one file per family: `MathEffects.cs`, `RandomEffects.cs`, `ClassicEffects.cs`, `MusicEffects.cs`), `EffectRegistry.cs`; Test `CatalogTests.cs`, `ExpressionTests.cs`

**Interfaces:**
- Consumes: Task 9 types.
- Produces: `public static class ExpressionCompiler { public static Func<ExprVars, float> Compile(string expression); }` (recursive-descent parser → `System.Linq.Expressions` → compiled delegate; throws `FormatException` with position on bad input). `public struct ExprVars { x,y,z,r,a,h,t,i,bass,mid,treble,level,beat }`. Functions: sin cos tan abs min max pow sqrt floor frac clamp mix(a,b,t) noise(x,y,z) step smoothstep; constant pi; operators + - * / % ^ unary -, parentheses, comparison returning 0/1.
- `ExpressionEffect` (Mode Rgb|Hsv, three expression strings). `EffectRegistry.All` lists every effect type with display name, family and default params (the app builds its picker from this).
- Effects (each with sensible default params, all deterministic from `Seed` + time): Math — `PlaneSweep, Spiral, RainbowAngle, SpherePulse, Ripples, Noise3D (aurora/plasma via palette), Fire, Lighthouse, HeightGradient`; Random — `Sparkle, RandomFill, Confetti, Meteors, Fireworks`; Classic — `Solid, Chase (chain order), Snowfall, Rain, Twinkle, Strobe`; Music — `BeatPulse, SpectrumByHeight, VuFill, BeatBurst`.

- [ ] **Step 1: Failing tests:** expression: `"sin(pi/2)"` → 1; `"x*2+y"` with x=1,y=3 → 5; `"clamp(-1,0,1)"` → 0; `"(1+"` → FormatException; 1000 LEDs × 30 evaluations < 20 ms. Catalog (one parameterized test over `EffectRegistry.All`): renders 2 s at 30 fps on a 400-LED cone without NaN/∞ and output within [0,1]; same seed → identical frames; different seed → different frames for Random family. Spot checks: `HeightGradient` bottom LED ≠ top LED; `VuFill` with Level 0.5 lights roughly the lower half (40–60 % of LEDs lit); `Sparkle` lights < 20 % of LEDs at default density.
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(effects): effect catalog and expressions`.

---

### Task 11: Modifiers, fixed-step simulation, groups, timeline, scenes, show store, baking

**Files:** Create `src/LightShow.Effects/Modifiers/{Trail.cs, Gravity.cs, Drift.cs, Spread.cs}`, `Show/{Timeline.cs, Clip.cs, GroupDefinition.cs, GroupInstanceEffect.cs, Scene.cs, Show.cs, ShowStore.cs, ShowRenderer.cs, Baker.cs}`; Test `ShowTests.cs`, `ModifierTests.cs`

**Interfaces:**
- Consumes: Task 9/10.
- Produces:
```csharp
public abstract class Modifier : Effect { public const double StepSeconds = 1.0 / 60; } // advance internal state in fixed steps up to localTime
public sealed class Clip { public string Id; public double Start, Duration, FadeIn, FadeOut; public Effect Content; }
public sealed class Track { public string Name; public BlendMode Blend; public float Opacity = 1; public int Priority; public Mask? Mask; public List<Clip> Clips; }
public sealed class Timeline { public string Name; public double Length; public string? MusicPath; public string? MusicHash; public List<Track> Tracks; }
public sealed class Scene { public string Name; public List<Layer> Layers; }
public enum GroupTimeMode { Loop, Crop, Stretch }
public sealed record ExposedParam(string Name, string ClipId, string ParamName);
public sealed class GroupDefinition { public string Id; public string Name; public double Length; public Timeline Content; public List<ExposedParam> Exposed; }
public sealed class GroupInstanceEffect : Effect { public string DefinitionId; public GroupTimeMode TimeMode; public Dictionary<string, ParamValue> Overrides; } // resolves definition via Show
public sealed class Show { public List<Palette> Palettes; public List<GroupDefinition> Groups; public List<Scene> Scenes; public List<Timeline> Timelines;
  public GroupInstanceEffect Detach(GroupInstanceEffect copy); } // clones definition as new id, points copy at it
public static class ShowStore { public static void Save(Show s, string path); public static Show Load(string path); }
public sealed class ShowRenderer { public ShowRenderer(Show show, LedGeometry geo, int seed = 1);
  public void RenderTimeline(Timeline t, double time, MusicFrame music, Span<Rgb> output); // seeks: if time < last or jump > 0.5 s → Reset all and re-simulate active clips from their start at StepSeconds
  public void RenderScene(Scene s, double time, MusicFrame music, Span<Rgb> output); }
public static class Baker { public static IReadOnlyDictionary<string, IReadOnlyList<Rgb[]>> Render(ShowRenderer r, Timeline t, double from, double to, double fps, Installation inst, int maxFramesSmallestDevice); }
// all devices get the same frame count; throws if count > maxFramesSmallestDevice; music = Silent
```
Modifier behavior: Trail: out = max(below, prev × decay^(dt)); Gravity: lit LEDs (luminance > threshold) emit particles at their position with color, accelerate −Y, bounce off floor with damping, splat onto 6 nearest LEDs, fade over lifetime; Drift: same particles with constant velocity or rotation around Y; Spread: blend each LED toward mean of its neighbors.
Group content is rendered with a nested `ShowRenderer` call on the definition's timeline at the mapped local time (Loop: t mod L; Crop: t ≥ L → transparent; Stretch: t × L / Duration). Fade in/out multiply the clip's alpha.

- [ ] **Step 1: Failing tests:** `Seek_MatchesStraightPlay` (timeline with Sparkle + Gravity: render straight 0→3 s at 30 fps vs jump 0 → 3 s and 3 → 1 → 3 s: last frames equal within 1e-4); `Fps_Independent` (Trail at 15 fps vs 60 fps, frame at t=2 s within 0.02); `Group_EditDefinition_UpdatesAllCopies`; `Group_Override_ReplacesParam`; `Group_TimeModes` (L=1 s, copy 2.5 s: Loop at 1.5 == definition at 0.5; Crop at 1.5 transparent; Stretch at 1.25 == definition at 0.5); `Detach_IsIndependent`; `ClipFade_RampsAlpha`; `Show_JsonRoundTrip` (scene + timeline + group + overrides + masks); `Baker_SameFrameCountPerDevice` and `Baker_ThrowsOverCapacity`.
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(effects): modifiers, groups, timeline, baking`.

---

### Task 12: Music analysis

**Files:** Create `src/LightShow.Effects/Music/{MusicAnalyzer.cs, MusicAnalysis.cs}`; Test `MusicTests.cs`

**Interfaces (Produces):**
```csharp
public sealed class MusicAnalysis { public double FrameRate /*100 Hz*/; public float[] Bass, Mid, Treble, Level /*each normalized 0..1 by 98th percentile*/;
  public double[] Beats; public double[] Onsets; public double Tempo; public double Duration; public float[] WaveformPeaks /*for UI, 200 per second*/;
  public MusicFrame At(double t); }  // BeatPulse = exp(-(t - lastBeat)/0.15); Beat/Onset true within ±1 analysis frame
public static class MusicAnalyzer { public static MusicAnalysis Analyze(ReadOnlySpan<float> mono, int sampleRate); }
public static class MusicAnalysisStore { public static void Save(MusicAnalysis a, string path); public static MusicAnalysis Load(string path); }
```
STFT 2048 window, hop = sampleRate/100, Hann, MathNet FFT. Bands: bass 20–150 Hz, mid 150–2000 Hz, treble 2000 Hz+. Onsets: spectral flux, adaptive threshold (median + k·MAD), peak-pick. Tempo: autocorrelation of onset envelope 60–200 BPM; beats: dynamic-programming beat tracking aligned to onsets.

- [ ] **Step 1: Failing tests:** `ClickTrack120_TempoAndBeats` (10 s, 44.1 kHz clicks every 0.5 s → tempo 120 ± 2, ≥ 90 % of beats within 30 ms of a click); `Sine60_IsBass`, `Sine5k_IsTreble` (mean band ratio > 5×); `Silence_NoNaN` (zeros, tempo 0, no beats); `Short_1s_NoThrow`; `At_BeatPulse_DecaysAfterBeat`; `Store_RoundTrip`.
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat(effects): music analysis`.

---

### Task 13: Whole-suite verification

- [ ] `dotnet build src/LightShow.slnx -warnaserror` → 0 warnings, 0 errors.
- [ ] `dotnet test src/LightShow.slnx` → all pass (hardware tests skipped without env var).
- [ ] With `LIGHTSHOW_TWINKLY_IP=192.168.178.63`: `dotnet test src/LightShow.Twinkly.Tests --filter Hardware` → pass, human confirms lights.

---

### Task 14: Device selection masks + device registry + installation groups (added 2026-12-20, user request)

**Files:**
- Modify: `src/LightShow.Core/Installation.cs` (add `Name`, `DeviceGroups`), `src/LightShow.Core/InstallationStore.cs` (round-trip new fields)
- Create: `src/LightShow.Core/DeviceRegistry.cs`, `src/LightShow.Core/DeviceRegistryStore.cs`
- Modify: `src/LightShow.Effects/LedGeometry.cs` (per-LED format + device groups), `src/LightShow.Effects/Masks.cs` (new masks)
- Test: `src/LightShow.Core.Tests/DeviceRegistryTests.cs`, `src/LightShow.Effects.Tests/DeviceMaskTests.cs`

**Interfaces (Produces):**
```csharp
// Core
public sealed class Installation { /* existing */ public string Name { get; set; } = "Installation";
  public Dictionary<string, List<string>> DeviceGroups { get; set; } = new(); } // group name -> device ids
public sealed class DeviceRegistry { public List<DeviceInfo> Devices { get; } = new();
  public void AddOrUpdate(DeviceInfo d);  // by Id; keeps user-given Name if the incoming Name is empty
  public bool Remove(string id); public DeviceInfo? Find(string id); }
public static class DeviceRegistryStore { public static void Save(DeviceRegistry r, string path); public static DeviceRegistry Load(string path); } // atomic, Version, InvalidDataException like other stores
// Effects
[Flags] public enum DeviceCapability { None = 0, WhiteChannel = 1 /* Rgbw, Aww */, FullColor = 2 /* Rgb, Rgbw */ }
public sealed class LedGeometry { /* existing */ public ColorFormat[] Format; public IReadOnlyDictionary<string, IReadOnlyList<string>> DeviceGroups; }
public sealed record DeviceSetMask(IReadOnlyList<string> DeviceIds) : Mask;           // 1 if LED's device in set
public sealed record DeviceCapabilityMask(DeviceCapability Required) : Mask;          // 1 if device has ALL required caps
public sealed record DeviceGroupMask(string GroupName) : Mask;                        // 1 if device in installation group; unknown group -> 0
public sealed record AllMask(IReadOnlyList<Mask> Masks) : Mask;                       // product of weights (empty -> 1)
```
All new masks registered for JSON polymorphism like existing masks.

- [ ] **Step 1: Failing tests:** `Registry_AddOrUpdate_KeepsUserName`; `Registry_Remove`; `RegistryStore_RoundTrip_AndRejectsNewerVersion`; `Installation_RoundTrip_NameAndGroups`; `DeviceSetMask_OnlySelectedDevice` (two VirtualDevices, Solid white masked to device B → only B's LEDs lit); `CapabilityMask_WhiteOnlyOnWhiteDevices` (RGB device + AWW device: white Solid with WhiteChannel mask lights only AWW LEDs); `DeviceGroupMask_UnknownGroup_LightsNothing`; `AllMask_CombinesSliceAndDevice`; `Masks_JsonRoundTrip` (all new masks); `Show_PlaysOnOtherInstallation` (DeviceSetMask referencing a missing device renders black, no exception).
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat: device selection masks, device registry, installation groups`.

---

### Task 15: Movie backup to PC with hash dedup (added 2026-12-20, user request)

**Files:**
- Create: `src/LightShow.Core/MovieStorage.cs` (`IMovieStorage`, `DeviceMovieInfo`, `DownloadedMovie`), `src/LightShow.Core/MovieBackup.cs` (service + index), tests `src/LightShow.Core.Tests/MovieBackupTests.cs`
- Modify: `src/LightShow.Twinkly/TwinklyDevice.cs` (+ `TwinklyApi.cs`) to implement `IMovieStorage`; tests `src/LightShow.Twinkly.Tests/MovieDownloadTests.cs` (+ hardware test, read-only)
- `VirtualDevice` implements `IMovieStorage` for tests.

**Interfaces (Produces):**
```csharp
public sealed record DeviceMovieInfo(string MovieId, string Name, int Fps, int LedsPerFrame, int FrameCount, string ByteFormat);
public sealed record DownloadedMovie(DeviceMovieInfo Info, byte[] RawFrames);
public interface IMovieStorage { Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default);
  Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default); } // null = firmware cannot export this movie
public sealed record BackupEntry(string Hash, string DeviceId, string DeviceName, string MovieName, string MovieId, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);
public sealed record BackupReport(int Saved, int AlreadyPresent, int NotDownloadable, IReadOnlyList<string> Errors);
public sealed class MovieBackup(string backupRoot) {
  public static string Hash(DownloadedMovie m);   // SHA-256 hex over RawFrames + "fps|leds|frames|format"
  public Task<BackupReport> BackupAsync(ILightDevice device, IMovieStorage storage, CancellationToken ct = default);
  public IReadOnlyList<BackupEntry> Index { get; } }
```
Layout: `<root>/movies/<hash>.bin`, `<hash>.json`, `<root>/index.json` (Version 1, atomic writes like the other stores). Skip download+write when `<hash>.bin` exists and re-hashes correctly; if a stored file is corrupt (hash mismatch), rewrite it. One device-level failure becomes an `Errors` entry, never aborts other movies.
Twinkly: find the download endpoint(s) in xled-docs and VERIFY on the real device with read-only GETs only (never upload, delete, or change mode/settings); if only the current/legacy movie is exportable, implement that and mark the rest NotDownloadable.

- [ ] **Step 1: Failing tests:** `Hash_SameContentDifferentName_Equal`; `Hash_OneByteChanged_Differs`; `Backup_SecondRun_AlreadyPresent` (VirtualDevice with 2 movies: run 1 Saved=2, run 2 AlreadyPresent=2, no file rewritten — check timestamps); `Backup_RenamedMovie_NotDuplicated_IndexHasAlias`; `Backup_CorruptStoredFile_Rewritten`; `Backup_NotDownloadable_Reported`; `Index_RoundTrip_AndRejectsNewerVersion`; Twinkly fake-handler tests for list/download parsing; hardware test (env-gated, read-only) lists movies.
- [ ] **Steps 2–4:** fail → implement → pass. **Step 5: Commit** `feat: back up device movies to PC with hash dedup`.

---

### Tasks 16–18 (added 2026-12-20, round 3 user requests)
Briefs live in the plan workspace (`task-16-brief.md`, `task-17-brief.md`, `task-18-brief.md`):
- **Task 16** Sphere shapes + coordinate units (Effects).
- **Task 17** Solid-color output path, frame cost model, frame limiter, FPS probe (Core + Twinkly).
- **Task 18** Backup hardening + backup at upload (Core) + MusicAnalysisStore exception fix.
Tasks 16–18 touch disjoint files and run in parallel with pathspec commits.

## Execution order / parallelism

Task 1 first. Then three independent tracks (separate projects, no shared files): **Twinkly** 2 → 3; **Scanning** 5 → 4 → 6 → 7 → 8; **Effects** 9 → 10 → 11 → 12. Task 13 last; Task 14 after the final-review fix wave.

## Plan 2 (next document)

Avalonia app (`LightShow.App`, `.Desktop`, `.Android`): camera adapters (FlashCap; Android Camera2 with locked AE/AWB/AF), scan wizard with stop guidance, 3D point view (shared by scanner, correction, preview), correction tools, manual slice check, verification stop UI, effect/scene editor, timeline + group editor, audio decode/playback library choice, waveform view, latency calibration, live output loop, bake + multi-controller sync group, `.lightshow` package export/import, device discovery UI.

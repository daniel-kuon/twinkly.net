# Whole-app review fixes (round 10) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fix what the three round-10 reviews found that matters: freezes in the scan and render libraries, lights or the hardware lease left on after a leave or Stop, data lost on Android or a crash, unchecked network and package input, flaky tests, confusing words and control order, and screens that do not fit a phone.

**Architecture:** Fixes go where every caller passes through: the driver for network input, `InstallationStore` for null lists, `ProjectPackage.Import` for package limits, `OutputEngine` for queued starts, `DeviceOutput` for hung sends, one `_left` guard on the Correct step's output. UX changes reuse what exists: `NetText.OneLine` for clipping, the Show screen's `ContainerQuery` mechanism for narrow layouts, `c:SectionMemory` for folding, the Installations delete flyout for confirmations. No new packages, no new pages.

**Tech Stack:** .NET 10, Avalonia 12 (FluentTheme), CommunityToolkit.Mvvm, xUnit v3 + Avalonia.Headless.XUnit, Microsoft.Extensions.Time.Testing (`FakeTimeProvider`).

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md`, section "Additions round 10"; the findings with scenarios are in `.superpowers/app-review/A-ux.md` (A), `B-app.md` (B) and `C-libs.md` (C). Item ids below (A-H1, B-M3, C-L9 …) refer to those files; read the item before its step. Every included item was checked against commit `3c39f04`; line numbers there may have drifted, so find code by name.

**Starts after** commit `3c39f04` on `feature/light-platform`. Tasks run in order; later tasks re-read files earlier ones changed (Tasks 3, 5 and 6 all touch `CorrectionViewModel.cs`; Tasks 6 and 7 both touch `ScanView.axaml`, `SetupWizardView.axaml`, `ShowView.axaml`).

## Global Constraints

- Build with 0 warnings (`TreatWarningsAsErrors` is on). After every task the touched test projects pass: `dotnet test src/LightShow.Core.Tests`, `src/LightShow.Scanning.Tests`, `src/LightShow.Effects.Tests`, `src/LightShow.Twinkly.Tests --filter "FullyQualifiedName!~Hardware"`, `src/LightShow.App.Tests`; build `src/LightShow.App.Desktop` (stop a running app first: it locks the bin).
- TDD: write the failing test, see it fail, then the code. The one exception is B-M5 (Android camera): no Android test host exists; it is checked by hand (Task 3).
- No new packages. No real hardware or network in tests (`VirtualDevice`, fake `DeviceFactory`, list `IDeviceDiscovery`, `FakeTwinkly` HTTP handler).
- Lights: nothing lights before an explicit press. Stop switches the lights off. Leaving a page or a step stops what it lit before the next one drives. One hardware lease (`DeviceSession.AcquireAsync`) for anything that lights or reconnects a device. Never DELETE `/movies` automatically (only "Clear all movies" does).
- Untrusted input (network replies, packages, picked files) is sanitised and capped where it enters; shown as text only.
- Every number box: `Converter={x:Static c:NumberText.*}` with `UpdateSourceTrigger=LostFocus`.
- Styles only in `src/LightShow.App/App.axaml` (new container queries go there, not into a view).
- Explanations behind `c:Help` ("?", `**bold**`); warnings at most 120 characters, safety warnings in `Border.warning`; clip composed messages with `NetText.OneLine(text, 120, "…")` (names cut to 40).
- A renamed UI label is renamed in `docs/USER-GUIDE.md` and `docs/QUICKSTART.md` too (Task 8 does all of them; Tasks 6 and 7 list what they renamed in their commit body).
- Screenshots only through `LIGHTSHOW_RENDER=1` tests; new ones go to `.superpowers/sdd/2026-12-22-app-review/` through `TestAppBuilder.ShotPath` (Task 5), which creates the folder.
- Commit with a pathspec only (`git add <paths>` then `git commit -m ... -- <paths>`), never `git add -A`, never push. Trailer: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

- A package whose installation has an LED pointing past its device's pixel count, or two LEDs with the same device and index: refused with "Nothing was imported.", workspace unchanged. Pinned by Task 4 `A_package_with_bad_installation_data_imports_nothing` (rows `index past the device` and `duplicate LED`).
- A device whose name is nothing but control or direction characters: listed under its address, never as an empty or invisible name. Pinned by Task 2 `A_name_of_only_control_characters_falls_back_to_the_address`.
- **Turn off** pressed while the screen is still leaving or a question is open: not offered (disabled), so it never races the leave. Pinned by Task 3 `Turn_off_waits_while_the_screen_is_leaving_or_asking`.
- The Fix step on a phone while placing by camera: the camera picture spans the width above the 3D view, nothing is cut off. Pinned by Task 7 `On_a_phone_the_scan_steps_stack_in_one_column` (Correct with `IsPlacing`).
- An old label left behind in the guide after the renames: the guide test lists them. Pinned by Task 8 `Guide_uses_the_current_labels`.

## Decisions where the reviews leave a choice

1. **BlobDetector (C-H1):** `int[]` maps of size w·h instead of dictionaries, and path compression while walking uphill. No "over-exposed" bail-out: a bright area becomes blobs over `MaxArea`, which are dropped already.
2. **Seek replay (C-H2):** `public const double MaxReplaySeconds = 20` on `ShowRenderer`; the summed modifier memory is capped by it (NaN and +∞ included). Older trails are approximated, as the existing `ponytail:` comment accepts.
3. **Neighbour table (C-H3):** an O(n²) top-6 insertion scan, same order and tie-break (distance, then index) as today. `ponytail:` note: about 25 ms at 5000 LEDs; a grid ring search beyond 20 000.
4. **Phase (C-M5):** when progress starts from 0 and more than 600 steps (10 s) are to be summed, sum only the last 600 and scale: `sum = windowSum * target / 600`. Exact for a constant formula, approximate for a moving one, and only at a reset or a fresh copy. C-L8 is not needed after this.
5. **Per-frame arrays (C-M3, partly):** `Compositor.Blend` and `ComposeRgba` rent `rendered`, `light` and `cover` from `ArrayPool<T>.Shared` (sliced to the LED count, cleared, returned in `finally`). LINQ, `EffectContext` and `Layer` reuse are deferred.
6. **FrameAligner (C-M4):** partners `a2` only within `max(50 px, 0.15 × diagonal of the reference points' bounding box)` of `a` (`grid.Within(a, radius, …)`), instead of every reference point.
7. **End LEDs (C-M6):** LED 0 (and the last) is an outlier when it is farther than `limit × gap` from both the next and the one after; so a wrong second LED does not flag a good first one. Doc comment updated.
8. **Network input (C-M1, B-M10):** in `TwinklyDevice.ConnectAsync`: `Name = NetText.OneLine(name, 64).Trim()`, the address when that is empty; `Id` = the MAC lower-cased if it matches `^[0-9a-f]{2}(:[0-9a-f]{2}){5}$`, else the address; `NumberOfLed` outside 0..76 800 → `InvalidDataException` (0 stays allowed: the app refuses it with its own message); `MovieCapacity` and `FrameRate` below 0 → 0. `TwinklyApi` reads replies with `ResponseHeadersRead` and `LoadIntoBufferAsync(1 << 20, ct)`. Discovery drops a reply whose payload address is not the sender's and clips the name to 64. In the app, `AddAtAsync` clips a new device's name to 40 and refuses an id that is not `NetText.OneLine(id, 64)`. Restricting package addresses to private ranges is not done.
9. **Hung send (C-M2):** after `_stop.Cancel()`, `DisposeAsync` waits one more `StopGrace`; if the send still runs, `public bool Abandoned` is true. `FrameRouter.StopAsync(turnOff: true)` switches off only the outputs that are not abandoned, then throws `TimeoutException("'{id}' did not stop sending in time; its lights may still be on.")` naming each abandoned one.
10. **Late lights on Correct (B-H1):** a `_left` flag (set first in `LeaveAsync`, cleared in `Entered`) makes `want` false in `SyncOutputCoreAsync`; plus `ct.ThrowIfCancellationRequested()` right after the `using (lease)` block of `LocateCamera`.
11. **Queued starts (B-M1):** `OutputEngine` replaces the `_stops` counter with a generation `CancellationTokenSource _gen`, as B-M1 describes; `StartAsync` calls a private `StopRunAsync()` that does not bump it.
12. **Device calls during another owner (B-M3):** Connect, Search (each found device), the address edit and Remove refuse while `session.HardwareOwner` is set, with `"'{owner}' is using the lights; try again when it is done."` in the item's `Status` (Search: `Notice`). The address edit keeps the old address.
13. **Turn off (A-M5):** `ShellViewModel.TurnOffCommand` runs the page-leave path on the current page (bounded by `LeaveWait`, `IsLeaving` set meanwhile), stops the output, then enters the same page again. Button "Turn off" beside `LightsState`, visible while `LightsOn`, enabled with `CanInteract`; tooltip "Stops what plays on the lights and switches them off".
14. **Persist now (B-H3):** `public virtual void SaveNow() { }` on `PageViewModel`; `CorrectionViewModel` overrides with `SaveIfDirty()`, `ScanPageViewModel` forwards to `Correction.SaveNow()`. `ShellViewModel.PersistNow()` flushes the document and calls `SaveNow()` on every page, each in its own try; never throws. Called from Android `OnPause` and `OnStop` (always) and first in the desktop `UnhandledException` handler. The corrections draft file (B-H3 "Better") is not done.
15. **Newer files (B-M6):** `LightShow.Core/FileVersion.cs`: `public sealed class NewerReleaseException(string message) : InvalidDataException(message)` and `public static void ThrowIfNewer(string json, int current, string path, string kind)` (peeks a top-level `Version` property, any case, with `JsonDocument`; the message is today's "…version N; this program reads up to…"). Used by `DeviceRegistryStore.Load` and `Workspace.LoadSettings` before deserializing. On it: settings use in-memory defaults and `SettingsService.Save` does nothing; devices stay read-only and the file is not moved. Notices: `"settings.json is from a newer LightShow: using defaults, and changes are not saved."` and `"devices.json is from a newer LightShow: the device list cannot be changed here."`. The `.bad` name stays as it is.
16. **A screen that fails to open (B-M2):** the shell wraps `now.Entered()`; `ShowViewModel.SwitchTo` wraps `entered.Entered()` and `Enter()` (message into its `Notice`). Message `NetText.OneLine($"'{title}' could not be opened: {e.Message}", 120, "…")`. The Scan screen's own step switch is not wrapped: its known cause (null lists) is fixed in `InstallationStore`.
17. **Package checks (B-H4):** run on every imported installation before anything is written; any failure throws `InvalidDataException("Installation '{id}' in the package: {reason}. Nothing was imported.")`. Rules: lists not null, no null entries; every device `0 < PixelCount ≤ 10 000`, all devices ≤ 100 000 LEDs; device `Id` and `Driver` non-empty and equal to `NetText.OneLine(x, 64)`; `Address` passes `DevicesViewModel.IsAddress` and is ≤ 253 characters; every LED's device is in `Devices`, `0 ≤ LocalIndex < PixelCount`, no two LEDs share a ref; positions finite. `Name` and device names become `NetText.OneLine(x, 60)`. (Not "exactly the expansion in order": the Installations screen may append a device's LEDs at the end.) `InstallationStore.Load` itself turns null `Devices`/`Leds` into `InvalidDataException` for every caller.
18. **Bake copy (B-M4):** `BakeViewModel.Bake` copies the show on the UI thread (`JsonSerializer.Deserialize<Show>(ShowStore.ToJson(show), ShowStore.Options)`) and picks the timeline or scene by its index in the copy.
19. **Words (A-H1, A-M2, A-M3, A-M4, A-H5, A-M7–A-M10, A-L1–A-L7, B-L1):** exact copy in Task 6.
20. **Property panel (A-H4):** one `LayerEditorView` with a `Part` styled property (`All`, `Track`, `Effect`) instead of two files. `All` (scenes, designer) is today's view; `Track` shows the Layer and Masks expanders without the title; `Effect` shows the title and every other section.
21. **Folding (A-M13):** `SectionMemory` gets `static readonly HashSet<string> ClosedAtFirst = ["Scenes", "ClipGroups"]`; such keys start closed. The Scenes and Clip groups areas of the Show screen become `Expander`s with those keys.
22. **Show thresholds (A-H6):** side panels get classes `left` / `right`; widths move from the view into `App.axaml` styles (left 280, right 360). `ContainerQuery ShowArea max-width:1000`: left folds (as today's rule), right width 320. `max-width:760`: right folds too. The `ToggleButton.panel` gets `left` / `right` and shows only for a folded side.
23. **Phone layout (A-H3):** container `StepArea` on the root `DockPanel` of `ScanView` and `CorrectionView`; side columns get `ScrollViewer.side` (default `DockPanel.Dock=Left`, `Width=320`), ScanView's picture grid becomes `UniformGrid Name="Pictures" Classes="pictures" Columns="2"`, Correction's camera border gets `Border.placing` (default `Dock=Left`, `Width=520`). `ContainerQuery StepArea max-width:700`: `.side` docks Top, `Width=NaN`, `MaxHeight=300`; `.pictures` `Columns=1`; `.placing` docks Top, `Width=NaN`, `Height=240`. Wizard rows (A-M15 too): `Grid ColumnDefinitions="Auto,*,Auto"` with the name box (`MinWidth=140`, `MaxWidth=240`, left) above the info lines in column 1, and the row lists in `MaxWidth="900" HorizontalAlignment="Left"`. Frame-rate rows `Auto,*` with a 12 px gap.

---

### Task 1: Scanning and rendering speed (libraries)

Items: C-H1, C-H2, C-H3, C-M3 (arrays), C-M4, C-M5, C-M6, C-L9 (Baker), C-L11 (StopDecoder size check, BlobDetector tests).

**Files:**
- Modify: `src/LightShow.Scanning/BlobDetector.cs`, `FrameAligner.cs`, `LedAssessor.cs`, `StopDecoder.cs`
- Modify: `src/LightShow.Effects/Show/ShowRenderer.cs`, `LedGeometry.cs`, `Compositor.cs`, `Catalog/Fx.cs`, `Show/Baker.cs`
- Test: `src/LightShow.Scanning.Tests/StopDecoderTests.cs`, `AssessmentTests.cs`; `src/LightShow.Effects.Tests/SeekTests.cs`, `EngineTests.cs`, `PhaseTests.cs`, `BakeIsolationTests.cs`

**Interfaces:**
- Produces: `public const double ShowRenderer.MaxReplaySeconds = 20;` `Baker.Render(...)` throws `ArgumentOutOfRangeException` for non-finite or non-positive `fps` and for `to <= from`. `StopDecoder.Decode` returns no LEDs (`ById` empty, `DecodeDiagnostics.UnalignedFrame` = the frame's index) when a pattern frame or `AllOnEnd` differs in size from `AllOff`, instead of throwing. No other signature changes.

- [ ] **Step 1: Write the failing tests**

```csharp
// StopDecoderTests
[Fact] Detect_on_an_all_bright_1280x720_frame_is_fast_and_finds_nothing
    // lit: 1280*720 bytes of 255, dark: zeros; one call to JIT, then timed
    Assert.Empty(blobs); Assert.True(ms < 200, $"{ms} ms");
[Fact] Detect_keeps_two_touching_leds_apart          // two 3x3 spots of 200 with centres 3 px apart, 120 between → Assert.Equal(2, blobs.Count)
[Fact] Decode_drops_the_view_when_a_frame_has_another_size
    // the 1280x720 synthetic capture of Decode_1280x720_WellUnderTwoSeconds, PatternFrames[2] replaced by a 640x360 image
    Assert.Empty(result.ById); Assert.Equal(2, diagnostics.UnalignedFrame);
[Fact] Align_5000_points_is_fast_and_junk_is_refused_fast
    // 5000 random points in 1280x720; moving = every other one shifted by (4, -3): found maps p to p + (4,-3) within 0.1 px, < 300 ms
    // moving = 1250 of them shifted + 3750 random: Assert.Null, < 300 ms
// AssessmentTests (20 LEDs of one device at (i * 0.05, 0, 0), all with 2 observations, residual 0, angle 10°)
[Fact] An_end_led_far_from_its_string_is_uncertain
    // LED 0 at (0, 1, 0): leds[0].Status == Uncertain, leds[1].Status == Measured; same for LED 19 at (0.95, 1, 0)
[Fact] A_wrong_second_led_leaves_the_first_measured
    // LED 1 at (0.05, 1, 0): leds[1].Status == Uncertain, leds[0].Status == Measured
// SeekTests (1000 LEDs; a 3600 s Solid clip on track 1, a 3600 s Trail clip on track 2 above it)
[Theory, InlineData("decay = 1"), InlineData("decay = formula 0.5 + 0*t")] Seeking_deep_into_a_clip_that_never_forgets_is_bounded
    // RenderTimeline(tl, 0) then timed RenderTimeline(tl, 3000): < 500 ms
// EngineTests
[Fact] Neighbors_match_brute_force_and_5000_build_fast
    // 500 LEDs on a 0.1 m grid (many equal distances): Neighbors equals a brute-force copy of today's sort (distance, then index) kept in the test
    // 5000 random LEDs: first access to Neighbors < 400 ms
[Fact] A_6000_led_scene_allocates_no_per_led_arrays_per_frame
    // scene: three Solid layers, the middle one BlendMode.Add; 10 warm-up frames, then 120 RenderScene calls
    Assert.True(bytesPerFrame < 16_000, $"{bytesPerFrame} B");   // GC.GetAllocatedBytesForCurrentThread
// PhaseTests
[Fact] A_formula_speed_first_rendered_a_day_in_is_fast_and_on_pace
    // PlaneSweep A: speed ExpressionParam("0.25 + 0*t"); B: ConstantParam(0.25); same geometry; first A.Render at localTime 86400 < 50 ms
    // every channel of A's output equals B's within 1e-3
// BakeIsolationTests
[Theory, InlineData(0, 0, 10), InlineData(double.NaN, 0, 10), InlineData(30, 5, 5), InlineData(30, 6, 5)]
Baker_refuses_a_bake_of_no_frames(double fps, double from, double to) → Assert.Throws<ArgumentOutOfRangeException>
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.Scanning.Tests` and `dotnet test src/LightShow.Effects.Tests`
Expected: the timing tests fail on time (seconds), the size test with `ArgumentException`, the end-LED tests with `Measured`, the Baker theory with no exception.

- [ ] **Step 3: Implement** Decisions 1–7; `StopDecoder.Decode` checks every frame's size against `AllOff` before the first `Detect` (the doc comment says so); `Baker.Render` checks `fps` and the range before counting. Update the `ponytail:` notes in `LedGeometry` and `ShowRenderer` and the `LedAssessor` summary.
- [ ] **Step 4: Run** both test projects plus `dotnet test src/LightShow.App.Tests` (the renderer and scan solver are used there). Expected: all pass, 0 warnings.
- [ ] **Step 5: Commit** (pathspec: the files above) with `-m "perf(libs): blob detection, frame alignment, seek replay, neighbour table and phase stay fast; end LEDs checked; no-frame bakes refused"` and the trailer.

---

### Task 2: Device input and stopping (libraries)

Items: C-M1, C-M2, C-L4, C-L5, C-L9 (upload).

**Files:**
- Modify: `src/LightShow.Twinkly/TwinklyDevice.cs`, `TwinklyDiscovery.cs`, `TwinklyApi.cs`
- Modify: `src/LightShow.Core/DeviceOutput.cs`, `FrameRouter.cs`
- Test: `src/LightShow.Twinkly.Tests/TwinklyDeviceTests.cs`, `src/LightShow.Core.Tests/FrameRouterTests.cs`

**Interfaces:**
- Produces: `internal static bool TwinklyDiscovery.TryParseReply(ReadOnlySpan<byte> reply, IPAddress from, [NotNullWhen(true)] out DiscoveredDevice? device)`; `public bool DeviceOutput.Abandoned { get; }`; `FrameRouter.StopAsync` throws `TimeoutException` naming abandoned devices (Decision 9). `TwinklyDevice.ConnectAsync` throws `InvalidDataException` (LED count) and `NotSupportedException` (firmware 1.x with more than 255 LEDs: `"'{Name}': firmware {fw ≤ 20} sends live frames to at most 255 LEDs; it has {n}. Update its firmware."`); `UploadMovieAsync` throws `ArgumentException` for 0 frames before any HTTP call.

- [ ] **Step 1: Write the failing tests**

```csharp
// TwinklyDeviceTests: FakeTwinkly gains `Func<string, string>? EditGestalt` (applied to the gestalt JSON) and `string? Mac`, `int? Leds`, `string? DeviceName`
[Fact] Connect_cleans_the_name_and_refuses_an_absurd_led_count
    // DeviceName = "a\u202Eb\n" + new string('x', 10000): Name has no '\n' and no '\u202E', Length <= 64
    // Leds = int.MaxValue → InvalidDataException; Leds = -1 → InvalidDataException; Leds = 0 → connects, PixelCount 0
[Fact] Connect_keeps_a_mac_id_and_falls_back_to_the_address_otherwise
    // Mac "44:17:93:DA:EB:BD" → Id "44:17:93:da:eb:bd"; Mac "x\ny" → Id "192.0.2.1"
[Fact] A_name_of_only_control_characters_falls_back_to_the_address      // "\u0007\u202E\n" → Name == "192.0.2.1"
[Fact] A_reply_over_one_megabyte_is_refused                             // EditGestalt pads 2 MB of spaces → HttpRequestException
[Fact] Firmware_1_with_more_than_255_leds_is_refused_at_connect
    // Firmware "1.99.0", Leds 300 → NotSupportedException containing "255"; Leds 200 → connects, a frame goes out
[Fact] Connect_resolves_a_host_name                                     // address "localhost" connects; "no-such-host.invalid" → SocketException
[Fact] An_upload_of_no_frames_sends_nothing                             // UploadMovieAsync([], 30) → ArgumentException; fake.Requests.Count unchanged
[Fact] Discovery_ParsesReply                                            // existing, now with IPAddress.Parse("192.168.178.63")
[Fact] Discovery_ignores_a_reply_naming_another_host_and_clips_the_name
    // same reply from 192.168.178.99 → false; name "N\n" + 200 × 'n' from the right sender → one line, Length <= 64
// FrameRouterTests (FakeTimeProvider)
[Fact] Stop_waits_out_a_hung_send_and_does_not_switch_that_device_off_over_it
    // HungDevice: SendFrameAsync awaits a gate and ignores the token, counts InFlight; SetOffAsync records InFlight at call time
    // router over HungDevice "hung" and VirtualDevice "ok"; send a frame; var stop = router.StopAsync(); advance 2 s, then 2 s
    var e = await Assert.ThrowsAsync<TimeoutException>(() => stop);
    Assert.Contains("'hung'", e.Message); Assert.Equal(0, hung.SetOffCalls); Assert.True(ok.IsOff); Assert.True(router.Outputs["hung"].Abandoned);
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.Twinkly.Tests --filter "FullyQualifiedName!~Hardware"` and `dotnet test src/LightShow.Core.Tests`
Expected: build error for `TryParseReply`'s new parameter and `Abandoned`, then the assertions above.

- [ ] **Step 3: Implement** Decisions 8 (driver part) and 9; `ConnectAsync` resolves with `await Dns.GetHostAddressesAsync(_address, AddressFamily.InterNetwork, ct)` and connects the `UdpClient` to `new IPEndPoint(addresses[0], TwinklyUdp.Port)`; the 1.x check sits before `_connected = true`. Update the `TimeoutException` doc on `FrameRouter.StopAsync`.
- [ ] **Step 4: Run** both projects and `dotnet test src/LightShow.App.Tests` (the app's engine uses `FrameRouter`). Expected: all pass, 0 warnings.
- [ ] **Step 5: Commit** (pathspec) with `-m "fix(libs): device replies sanitised and capped; a hung send is not switched off over; host names resolved without blocking; v1 firmware over 255 LEDs and empty uploads refused"` and the trailer.

---

### Task 3: App lights and hardware lease

Items: B-H1, B-H2, B-M1, B-M3, B-M5, B-L3, B-L5, A-M5.

**Files:**
- Modify: `src/LightShow.App/Pages/CorrectionViewModel.cs` (`_left`, `LocateCamera`)
- Modify: `src/LightShow.App/ViewModels/DevicesViewModel.cs` (`OpenTestAsync`, `WithDeviceAsync`, `DiscoverAsync`, `ChangeAddress`, `RemoveAsync`)
- Modify: `src/LightShow.App/OutputEngine.cs` (generation token)
- Modify: `src/LightShow.App/Pages/ShowViewModel.cs` (`SwitchTo` counter)
- Modify: `src/LightShow.App/ViewModels/ShellViewModel.cs` (`TurnOffCommand`, `IsClosing`), `src/LightShow.App/Views/MainView.axaml` (Turn off button)
- Modify: `src/LightShow.App.Android/Platform/Camera2CameraSource.cs`
- Test: `CorrectionTests.cs`, `DevicesTests.cs`, `OutputEngineTests.cs`, `ShowTests.cs`, `TopBarTests.cs` (all in `src/LightShow.App.Tests`)

**Interfaces:**
- Produces (`ShellViewModel`): `IAsyncRelayCommand TurnOffCommand` (CanExecute `CanInteract && LightsOn`), `[ObservableProperty] bool IsClosing { get; private set; }` set first in `ShutdownAsync`; `CanInteract => !IsLeaving && !IsClosing && Document?.ConfirmText == null`.
- Produces (view): `Button Name="TurnOffButton"` in `MainView`'s top bar.

- [ ] **Step 1: Write the failing tests**

```csharp
// CorrectionTests
[Fact] A_late_request_for_the_lights_after_leaving_lights_nothing
    // "a" loaded; await vm.LeaveAsync(); vm.OnLights = true; vm.SelectedIndex = 3; let the sync settle (advance _time)
    Assert.False(_engine.IsRunning); Assert.Empty(_device.SentFrames);
    // vm.Entered(); vm.OnLights = true → UntilLit: the selected LED blinks again
// DevicesTests
[Fact] A_frame_rate_test_opened_while_the_screen_is_left_holds_nothing
    // a device whose ConnectAsync awaits a gate; var open = item.TestCommand.ExecuteAsync(null); await vm.LeaveAsync(); gate.SetResult(); await open;
    Assert.Null(vm.Test); Assert.Null(session.HardwareOwner);
[Fact] Device_calls_wait_while_another_owner_has_the_lights
    // using var l = await session.AcquireAsync("Bake");
    // Connect: device connect count unchanged, item.Status == "'Bake' is using the lights; try again when it is done."
    // Search: vm.Notice is that text, nothing added; Remove: item still listed; address edit: Info.Address unchanged
// OutputEngineTests
[Fact] A_start_waiting_behind_another_is_cancelled_by_stop_and_holds_no_lease
    // device ConnectAsync awaits a gate; var a = engine.StartAsync(inst, show, owner: "A"); var b = engine.StartAsync(inst, show, owner: "B");
    // await engine.StopAsync(); gate.SetResult();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b); Assert.Null(session.HardwareOwner); Assert.False(engine.IsRunning);
// ShowTests
[Fact] Two_part_switches_in_a_row_stay_switching_until_both_are_done
    // a scene playing on the lights through a device whose SetOffAsync awaits a gate; EnterTimeline, then select the scene again, then the timeline
    Assert.True(vm.IsSwitching);  /* gate.SetResult() */  /* then */ Assert.False(vm.IsSwitching);
// TopBarTests
[Fact] Turn_off_stops_what_plays_and_stays_on_the_screen
    // shell over fakes on Show; engine started and playing TestPattern.White
    await shell.TurnOffCommand.ExecuteAsync(null);
    Assert.False(shell.LightsOn); Assert.True(device.IsOff); Assert.IsType<ShowViewModel>(shell.CurrentPage);
[Fact] Turn_off_waits_while_the_screen_is_leaving_or_asking
    // lights on; document.ConfirmText set (an open question) → !TurnOffCommand.CanExecute(null); same while IsLeaving
[Fact] Closing_blocks_the_screen                        // _ = shell.ShutdownAsync(); Assert.False(shell.CanInteract)
[AvaloniaFact] The_turn_off_button_shows_only_while_the_lights_are_on   // MainView: TurnOffButton.IsVisible false, then true after the engine starts
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~CorrectionTests|FullyQualifiedName~DevicesTests|FullyQualifiedName~OutputEngineTests|FullyQualifiedName~ShowTests|FullyQualifiedName~TopBarTests"`
Expected: build errors (`TurnOffCommand`, `IsClosing`), then the assertions.

- [ ] **Step 3: Implement**
  - Decision 10 (Correct), Decision 11 (engine; capture `var gen = _gen.Token` before `_starting.WaitAsync`, link it with `ct`, pass the linked token to `WaitAsync`, `AcquireAsync` and `ConnectAsync`, check `gen.IsCancellationRequested` under `Sync` where `stops != _stops` is checked today).
  - B-H2: `OpenTestAsync` captures `var visit = _identify.Token`; the lease is kept and `Test` set only if `!visit.IsCancellationRequested`; the run joins `_identifying` as `ShowAsync` does; `WithDeviceAsync` takes the token and passes it to `AcquireAsync` and `ConnectAsync`.
  - Decision 12 (one private `string? Busy()` returning the refusal text or null, used by the four operations).
  - B-L3: `private int _switches;` `IsSwitching = true; _switches++` before the await, `IsSwitching = --_switches > 0` in the `finally`.
  - Decision 13 and B-L5 in the shell; the button in `MainView` beside `LightsState` (`IsVisible="{Binding LightsOn}"`).
  - B-M5 in `Camera2CameraSource`: the catch covers every exception (`opened.TrySetCanceled(); configured.TrySetCanceled(); await StopAsync();` then rethrow, an OCE as an OCE); `OnOpened`: `if (!opened.TrySetResult(camera)) camera.Close();`; `OnConfigured`: `if (!configured.TrySetResult(session)) session.Close();`.
- [ ] **Step 4: Run** `dotnet test src/LightShow.App.Tests`; build `src/LightShow.App.Desktop`; build `src/LightShow.App.Android` if the Android workload is installed (else say so in the report). Expected: all pass, 0 warnings.
- [ ] **Step 5: Check B-M5 by hand** if a phone is at hand: leave Scan during "Starting the camera…", come back, Start camera works. Otherwise list it as unchecked in the report.
- [ ] **Step 6: Commit** (pathspec) with `-m "fix(app): nothing lights after leaving Correct or Devices; Stop cancels a queued start; device calls wait for the lights' owner; Turn off in the top bar; closing blocks the screen; Android camera closed when a start is abandoned"` and the trailer.

---

### Task 4: App data safety and untrusted input

Items: B-H3, B-H4, B-M2, B-M4, B-M6, B-M10, B-L2.

**Files:**
- Create: `src/LightShow.Core/FileVersion.cs` (Decision 15)
- Modify: `src/LightShow.Core/InstallationStore.cs` (null lists), `src/LightShow.Core/DeviceRegistryStore.cs` (`ThrowIfNewer`)
- Modify: `src/LightShow.App/Workspace.cs` (`LoadSettings`), `src/LightShow.App/SettingsService.cs`, `src/LightShow.App/ViewModels/DevicesViewModel.cs` (`Entered` on newer, `AddAtAsync` name/id)
- Modify: `src/LightShow.App/ViewModels/PageViewModel.cs` (`SaveNow`), `src/LightShow.App/Pages/CorrectionViewModel.cs`, `src/LightShow.App/Pages/ScanPageViewModel.cs`, `src/LightShow.App/ViewModels/ShellViewModel.cs` (`PersistNow`, `Entered` wrap), `src/LightShow.App/App.axaml.cs` (crash handler), `src/LightShow.App.Android/MainActivity.cs` (`OnPause`, `OnStop`)
- Modify: `src/LightShow.App/Pages/ShowViewModel.cs` (`SwitchTo` wrap), `src/LightShow.App/Pages/BakeViewModel.cs` (copy)
- Modify: `src/LightShow.App/Pages/ProjectPackage.cs` (`Check`), `src/LightShow.App/Platform/StorageFilePicker.cs` (`CopyMusicAsync`)
- Test: `src/LightShow.Core.Tests/InstallationTests.cs`; `src/LightShow.App.Tests/ScanPageTests.cs`, `ShellViewTests.cs`, `BakeTests.cs`, `SettingsServiceTests.cs`, `DevicesTests.cs`, `MusicTests.cs`

**Interfaces:**
- Produces: `NewerReleaseException`, `FileVersion.ThrowIfNewer` (Decision 15); `public virtual void PageViewModel.SaveNow()`; `public void ShellViewModel.PersistNow()`; `internal static async Task<string> StorageFilePicker.CopyMusicAsync(Stream from, string folder, string name, long maxBytes = 512L << 20)` (writes `<copy>.part`, moves it to the free name on success, deletes the part in `finally`; over the cap → `InvalidDataException("'{name}' is larger than 512 MB.")`); `private static void ProjectPackage.Check(string id, Installation inst)` (Decision 17).

- [ ] **Step 1: Write the failing tests**

```csharp
// ScanPageTests
[Fact] Persist_now_saves_open_corrections
    // ScanPage on Correct with "a"; Correction.SelectedIndex = 3; MarkCorrectCommand; shell = new ShellViewModel([scanPage], new StartupInfo())
    shell.PersistNow(); Assert.Equal(LedStatus.Manual, _ws.LoadInstallation("a").Leds[3].Status);
// ShellViewTests
[Fact] A_screen_that_fails_to_open_says_so_and_the_top_bar_still_follows
    // BrokenPage : PageViewModel, IInstallationPage, Title "Broken", Entered throws new InvalidOperationException("boom")
    Assert.Equal("'Broken' could not be opened: boom", shell.Notice);
    // page.Selected = choice "b" (raises PropertyChanged) → settings.LastInstallationId == "b"
// BakeTests
[Fact] A_bake_renders_the_show_as_it_was_when_bake_was_pressed
    // FakeDevice connect awaits a gate; start BakeCommand (not awaited); set the clip's Solid color to blue; release; await
    // every uploaded frame is the color before the change
[Theory] A_package_with_bad_installation_data_imports_nothing(string row)
    // rows: "Leds null", "Devices null", "a null LED", "PixelCount 2000000000", "101 devices of 1000", "LED of an unknown device",
    //       "index past the device", "duplicate LED", "address with a space", "id with a line break", "position 1e39"
    var e = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(other, Zip(...)));
    Assert.EndsWith("Nothing was imported.", e.Message); Assert.Empty(other.InstallationIds());
[Fact] Imported_names_are_one_line_of_at_most_60_characters
    // installation and device name: new string('n', 300) with "\n" at 10 → no '\n', Length <= 60
// SettingsServiceTests
[Fact] A_settings_file_from_a_newer_release_is_kept_and_not_overwritten
    // write {"Version":2,"DisplayUnit":"Feet"}; new SettingsService; Settings.DisplayUnit = Percent
    Assert.Equal(before, File.ReadAllBytes(path)); Assert.Contains("newer", startup.Notice); Assert.False(File.Exists(path + ".bad"));
// DevicesTests
[Fact] A_device_list_from_a_newer_release_stays_read_only_and_untouched
    // devices.json {"Version":2,"Devices":[]}; vm.Entered() → IsReadOnly, Notice contains "newer", no .bad file, bytes unchanged after DiscoverCommand
[Fact] A_found_device_with_a_long_name_is_listed_under_one_short_line
    // a VirtualDevice named new string('A', 500) + "\nX" at the address; Add → Items[0].Name has no '\n', Length <= 40
// MusicTests
[Fact] A_music_copy_that_fails_half_way_leaves_no_file          // a stream that throws after 1 MB → throws; MusicFolder empty
[Fact] A_music_file_over_the_cap_is_refused_and_leaves_no_file  // maxBytes 1 MB, 2 MB stream → InvalidDataException; folder empty
// InstallationTests (Core)
[Fact] Load_refuses_null_lists                                  // {"Leds":null} and {"Devices":null} → InvalidDataException
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.Core.Tests` and `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~ScanPageTests|FullyQualifiedName~ShellViewTests|FullyQualifiedName~BakeTests|FullyQualifiedName~SettingsServiceTests|FullyQualifiedName~DevicesTests|FullyQualifiedName~MusicTests"`
Expected: build errors (`PersistNow`, `CopyMusicAsync`), then the assertions.

- [ ] **Step 3: Implement** Decisions 8 (app part), 14, 15, 16, 17, 18. `PickMusicAsync` calls `CopyMusicAsync`. `MainActivity.OnPause` and `OnStop` call `App.Services?.GetService<ShellViewModel>()?.PersistNow()`; `OnStop` still calls `Shutdown()` only when finishing. The crash handler: `shell.PersistNow(); shell.LightsOffNow(...)`.
- [ ] **Step 4: Run** `dotnet test src/LightShow.Core.Tests`, `dotnet test src/LightShow.App.Tests`; build Desktop (and Android if available). Expected: all pass, 0 warnings.
- [ ] **Step 5: Commit** (pathspec) with `-m "fix(app): corrections saved when Android stops the app and on a crash; packages, device names and music copies checked; newer settings and device lists kept; a bake renders a copy; a screen that fails to open says so"` and the trailer.

---

### Task 5: Flaky tests and screenshot folders

Items: B-M7, B-M8, B-M9; the screenshot tests that do not create their folder.

**Files:**
- Modify: `src/LightShow.App/Pages/CorrectionViewModel.cs` (`VerificationViewModel.SetInstallation`: reset first, then `CaptureCancelCommand.Execute(null)`, as B-M7 shows)
- Modify: `src/LightShow.Core/VirtualDevice.cs` (adds to `SentFrames` and `SolidColors` under `lock` on the list)
- Modify: `src/LightShow.App.Tests/TimelineTests.cs` (line ~75 document; line ~1242 `Until`), `BakeTests.cs`, `MusicTests.cs`, `CorrectionTests.cs` (`UntilLit` reads under the lock), `ShellViewTests.cs` (`TestAppBuilder.ShotPath`), `DesignerTests.cs`, `ExpressionBoxTests.cs`, `ScanPageTests.cs`, `ShowTests.cs`, `SetupWizardTests.cs`

**Interfaces:**
- Produces: `public static string TestAppBuilder.ShotPath(string round, string file)` — `<repo>/.superpowers/sdd/<round>/<file>`, creating the folder. Tasks 7 and 8 use it with round `"2026-12-22-app-review"`.

- [ ] **Step 1: Apply the test-side fixes of B-M8 and B-M9 exactly as written there:** `TimelineTests` document `new ShowDocument(_ws, new FakeTimeProvider(), a => a())` and `await Until(() => _device.SentFrames.Count + _device.SolidColors.Count > 0, "a frame on the device")`; the same document in `BakeTests` (both places) and `MusicTests`; every `new OutputEngine(` in `BakeTests` gets `post: a => a()`; every `new BakeViewModel(` in tests without a document gets the same fake-clock document. Rule (comment at the top of `TestDevices.cs`): a plain `[Fact]` never builds an engine, document, calibration, music, scan or correction object without `post` (and a fake clock where it has one).
- [ ] **Step 2: Apply B-M7** in `SetInstallation` (the comment says why the order matters) and the `VirtualDevice` lock.
- [ ] **Step 3: Add `ShotPath`** and use it in the six screenshot helpers (`DesignerTests` ×2, `ExpressionBoxTests`, `ScanPageTests`, `ShellViewTests`, `ShowTests`, and `SetupWizardTests` in place of its own `CreateDirectory`).
- [ ] **Step 4: Run the suite ten times**

Run: `dotnet build src/LightShow.App.Tests` then `for i in $(seq 10); do dotnet test src/LightShow.App.Tests --no-build 2>&1 | grep -E "Failed|Cleanup Failure|Passed!"; done`
Expected: ten "Passed!" lines, no "Failed", no "Cleanup Failure". Then `LIGHTSHOW_RENDER=1 dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~Screenshot"` after deleting `.superpowers/sdd/2026-12-22-ui-restructure`: passes and the folder is back.

- [ ] **Step 5: Commit** (pathspec) with `-m "test(app): flaky tests fixed at their causes; screenshot tests create their folders"` and the trailer.

---

### Task 6: One word per thing

Items: A-H1, A-H5, A-M2, A-M3, A-M4, A-M7, A-M8, A-M9, A-M10, A-L1, A-L2, A-L3, A-L4, A-L5, A-L6, A-L7, B-L1.

**Files:**
- Modify: `src/LightShow.App/Pages/ScanView.axaml`, `ScanView.axaml.cs` (drop `CancelText`), `ScanViewModel.cs`, `StopCaptureService.cs`, `ScanPageViewModel.cs`
- Modify: `src/LightShow.App/Pages/CorrectionView.axaml`, `CorrectionViewModel.cs`, `SetupWizardView.axaml`
- Modify: `src/LightShow.App/Views/DevicesView.axaml`, `ViewModels/DevicesViewModel.cs`, `Views/MusicView.axaml`, `Views/SettingsView.axaml`, `ViewModels/CalibrationViewModel.cs`, `ViewModels/FrameRateTestViewModel.cs`, `ViewModels/ShellViewModel.cs`
- Modify: `src/LightShow.App/Pages/BakeView.axaml`, `BakeViewModel.cs`, `BackupView.axaml`, `ShowView.axaml`, `LayerEditorView.axaml`, `EffectEditorParts.cs`, `DesignerView.axaml`, `EffectLibraryView.axaml`, `TimelineViewModel.cs`
- Test: `src/LightShow.App.Tests/TextTests.cs` and the tests that assert old copy (update them; grep the old strings)

**Interfaces:**
- Produces: `internal static string CorrectionViewModel.LedName(Installation inst, LedRef led)` → `"{device name ≤ 40}, LED {LocalIndex + 1}"` (device id when the device is not in the installation); `internal static string ParamViewModel.Humanize(string key)`; `public static FuncValueConverter<ExpressionMode, string> LayerViewModel.ModeText` ("RGB", "HSV"); `LayerViewModel.Channel1Label/Channel2Label/Channel3Label` (raised with `Mode`); `LayerViewModel.PriorityText` (`""` for 0, else `"priority N"`); `BakeViewModel.IsSceneSource`.

Copy (exact; "→" means replaces):
- Camera position = **view**: "Capture stop" → "Capture this view"; "Remove last stop" → "Remove last view"; "Unsaved stops" → "Unsaved views"; `ScanStopItem` "View {n}: {d} LEDs"; in every user-visible string of `ScanViewModel.cs` and `StopCaptureService.cs` "stop"/"stops" meaning a camera position → "view"/"views" ("Stop {n} of about {k}: …" → "View {n} of about {k}: …", "Remove view {n}? It is not saved.", "…from two or more views.", "until the view is done"). Identifiers and file names (`AddStopCommand`, `.stops.json`) stay. `RescanWarning`: `"{n} LEDs were placed by hand. Saving a scan computes all positions again: those are lost."`.
- Halting running work = **Stop …**, visible only while it runs (`IsVisible` on the running flag, no disabled grey button): Scan (both screens) "Stop capture" (`AddStopCommand.IsRunning`); Devices and wizard Lights "Stop search" (`DiscoverCommand.IsRunning`); Correct "Stop filling" (`FillGapsCommand.IsRunning`), "Stop placing" (`IsPlacing`); Check "Stop check" (`Verification.CaptureCommand.IsRunning`); wizard Fix "Stop fixing" (`FixAllCommand.IsRunning`); Bake "Stop baking"; Backup "Stop copying"; Music "Stop loading". "Cancel" stays only for leaving the wizard and in question bars.
- Scan screen steps: "1 Scan", "2 Fix", "3 Check" (a switch in `StepLabel`, not the enum name).
- Real lights: Show transport and Correct/Check both a `CheckBox` "On the real lights" with `ToolTip.Tip="Also play on the lights, not only in the view"` (the Correct toggle switch goes).
- LED rows: `"{LedName}, · {status}, {Confidence*100:0} % sure"` written as `"Tree string, LED 41 · uncertain, 30 % sure"`; statuses measured / uncertain / not seen / by hand; check issues `"Tree string, LED 41: 12 px off"` and `"…: behind the camera"`; the Selected LED line starts with the same name. On a wall the empty hint says "Tap an LED in the view or pick one from the list."
- Labels from keys: capital first letter, camelCase and `_` split, the rest lower case; `x`/`y`/`z` → `X`/`Y`/`Z`; help is still looked up by the key. Also for a designed parameter with an empty Label.
- Expression: labels before the boxes "Base", then "Red / Green / Blue" or "Hue / Saturation / Brightness"; modes shown "RGB", "HSV". Device summary format `ToUpperInvariant()` ("RGB", "RGBW", "AWW"); "fw {0}" → "Firmware {0}" (Devices and wizard).
- Designer: one heading row above the parameter rows with the same columns: "Name in formulas", "Type", "Label", "Description". Banner: `Editing effect '{name}' — every clip and layer that uses it changes.`. "Remove" → `Button Name="DeleteEffect"` "Delete effect…" with a flyout (as Installations' delete): `Border.warning` "Deletes the effect from the show. Not while clips or layers use it." and a button "Delete the effect" bound to `RemoveDesignCommand`. "Edit" and "Edit design…" → "Edit effect…".
- Clip groups: heading "Clip groups", help "A clip group is a piece of timeline to reuse. Its **copies** all follow it."; "Group the selected clips" → "Group selected clips"; "Place copy" → "Place a copy at playhead"; "Edit group" → "Edit clip group"; placeholder "Clip group name"; `EditingTitle` "Editing clip group '{name}': every copy follows."; "Preview a group" → "Preview a device group".
- Small labels: layer row `PriorityText`; "− Clips" → "− Clip"; preset "Delete" → "Delete preset". Enter presses Add in the Devices and wizard address boxes and Save as preset in the preset box (`TextBox.KeyBindings`); the wizard's Next `IsDefault="True"`. Bake: "Bake and play" `Classes="accent"`; "Clear all movies on the devices…" in its own `WrapPanel` below with `Margin="0,12,0,0"`; From `IsEnabled="{Binding !IsSceneSource}"`. Wizard question: "Keep it", "Delete it", "Continue setup". The wizard's `NeedsALook` TextBlock goes (the hint has the number). Settings: two `RadioButton`s "Meters" and "Percent of the installation"; the layer editor's "Saved in" → "Unit" with choices shown "m" and "% of installation".
- Wall Check step: the Automatic check section `IsVisible="{Binding IsTree}"`; Z− and Z+ hidden when `IsFlat` (the nudge row becomes `UniformGrid Rows="1"`).
- B-L1: shell notice `"'{title}' is slow to stop. Wait before using the lights here."`; calibration hint `"'{name ≤ 30}' is not calibrated: using the {ms} ms of '{last ≤ 30}'."`; the device-list, add, and frame-rate notices that append `e.Message` go through `NetText.OneLine(…, 120, "…")`; `SetupWizardViewModel.Clip` stays as the one-line wrapper over `NetText.OneLine`.

- [ ] **Step 1: Write the failing tests**

```csharp
// TextTests
[Fact] Halting_buttons_say_stop_and_show_only_while_running
    // every Button whose Command binding ends in "CancelCommand" or is "StopPlacingCommand", except the wizard's own {Binding CancelCommand}:
    // Content starts with "Stop " and the element has an IsVisible binding
[Fact] Scan_texts_call_a_camera_position_a_view
    // string literals in Pages/ScanViewModel.cs and Pages/StopCaptureService.cs, and literal Text/Content in Pages/ScanView.axaml:
    // none matches @"\b[Ss]tops?\b" except "Stop capture"
// CorrectionTests
[Fact] Led_rows_name_the_device_and_count_from_one
    // device "dev" named "Tree string"; LED LocalIndex 40 Uncertain, confidence 0.3
    Assert.Equal("Tree string, LED 41", CorrectionViewModel.LedName(inst, led.Ref));
    Assert.Contains(vm.Rows, r => r.ToString() == "Tree string, LED 41 · uncertain, 30 % sure");
// EffectEditorTests
[Theory, InlineData("radius", "Radius"), InlineData("innerRadius", "Inner radius"), InlineData("color_speed", "Color speed"), InlineData("x", "X")]
Parameter_keys_become_labels(string key, string label) → Assert.Equal(label, ParamViewModel.Humanize(key))
[Fact] Expression_channels_are_labelled_by_mode   // Rgb → ("Red","Green","Blue"); Hsv → ("Hue","Saturation","Brightness"); ModeText "RGB"/"HSV"
// ScanPageTests
[Fact] Scan_screen_steps_are_scan_fix_check       // StepLabel: "1 Scan", "2 Fix", "3 Check"
// DevicesTests
[Fact] Device_summary_shows_the_format_in_capitals // "40 LEDs · RGB · 10.0.0.1"
[AvaloniaFact] Enter_in_the_address_box_adds_the_device
// ShellViewTests / MusicTests / ScanPageTests
[Fact] Warnings_stay_within_120_characters_with_long_names
    // shell slow-leave notice with a 60-char title; calibration hint with two 60-char device names; RescanWarning with 99999 manual LEDs:
    // each Length <= 120 and no '\n'
// CorrectionTests
[AvaloniaFact] On_a_wall_the_check_step_hides_the_automatic_check_and_depth_buttons
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~TextTests|FullyQualifiedName~CorrectionTests|FullyQualifiedName~EffectEditorTests|FullyQualifiedName~ScanPageTests|FullyQualifiedName~DevicesTests|FullyQualifiedName~ShellViewTests"`
Expected: build errors (`LedName`, `Humanize`, `ModeText`), then the assertions.

- [ ] **Step 3: Implement** the copy above. Grep the tests for every replaced string ("Capture stop", "Stop 1 of", "Unsaved stops", "Real lights", "Place copy", "Edit group", "Designing", "fw ", "prio", "Correct\"" in step labels, "Keep", "Back" in the wizard question) and update them in the same change.
- [ ] **Step 4: Run** `dotnet test src/LightShow.App.Tests`; build Desktop. Expected: all pass, 0 warnings.
- [ ] **Step 5: Commit** (pathspec) with `-m "fix(app): one word per thing: views, Stop buttons that show while running, the Fix step, LED and device names, readable labels, clip groups"`; the commit body lists the renamed labels for Task 8; then the trailer.

---

### Task 7: Order and layout

Items: A-H2, A-M1, A-H4, A-M13, A-M14, A-H6, A-H3, A-M15.

**Files:**
- Modify: `src/LightShow.App/App.axaml` (Show thresholds, `StepArea` query, side/pictures/placing defaults)
- Modify: `src/LightShow.App/Pages/ScanView.axaml` (order, Expander, container, classes), `CorrectionView.axaml` (container, classes; the `ponytail:` note about the phone goes)
- Modify: `src/LightShow.App/Pages/ShowView.axaml` (panel classes, Scenes and Clip groups Expanders, timeline property order), `LayerEditorView.axaml`, `LayerEditorView.axaml.cs` (`Part`)
- Modify: `src/LightShow.App/Controls/SectionMemory.cs` (`ClosedAtFirst`)
- Modify: `src/LightShow.App/Pages/SetupWizardView.axaml` (rows, Scan later in the bottom bar), `SetupWizardViewModel.cs` (no-camera hint), `src/LightShow.App/Views/FrameRateTestView.axaml`
- Test: `src/LightShow.App.Tests/ScanPageTests.cs`, `ShowTests.cs`, `SetupWizardTests.cs`, `ShellViewTests.cs`

**Interfaces:**
- Produces: `public enum EditorPart { All, Track, Effect }` and `StyledProperty<EditorPart> LayerEditorView.PartProperty` (default `All`); names for tests: ScanView `ModeBox`, `CameraBox`, `Guidance`, `CaptureButton`, `ViewsList`, `ComputeButton`, `MoreSettings` (Expander, key `"ScanMore"`), `Side`, `Pictures`; CorrectionView `Side`, `Placing`; ShowView `TrackHeading`, `TrackName`, `ClipHeading`, `ScenesSection`, `ClipGroupsSection`; wizard `ScanLaterButton`.

Order and copy:
- Scan step 1, top to bottom: `RescanWarning`; "What is scanned" + size; **Camera** combo, Start camera, Fixed exposure + slider with `c:Help` "Move the slider until the picture is **nearly black** and the lights are small separate dots. Left is darker."; `Guidance` (SemiBold, wrap; moved here from the bottom); the warning box, **Capture this view** (accent), Stop capture; the views list, the ring, Remove last view | Start over; **Compute positions** | **Save** (`Classes.accent="{Binding Unsaved}"`); `Expander` "More settings" (`c:SectionMemory.Key="ScanMore"`, closed at first: add the key to `ClosedAtFirst`) with Hold per pattern, Shorter…, Pattern brightness (help "Usually left as they are: **Hold** 400 ms, **as soon as the lights change** on, **brightness** 0.5. Few LEDs found: lower the brightness, or untick and raise Hold to 700 ms."), Demo (help "Runs the whole scan **without hardware**: the real devices are not touched."), Save debug frames (help "Keeps the pictures of each view in **scan-debug** in the workspace, to see why few LEDs were found."). Decoded, Status and Warning stay at the bottom.
- Timeline properties: heading "Track" + `c:Help` (today's `LayerHelp` timeline text) → "Name" label + box → `p:LayerEditorView Part="Track"` (blend, priority, opacity, white, masks) → heading "Clip" + its help → start, length, fades → group-copy sections as today → `p:LayerEditorView Part="Effect"`. With `Part="Track"` the Layer expander header reads "Blend and look" (the track name is in the box above). Scene and designer keep `Part="All"`.
- Wizard Scan step: "Scan later" (`ScanLaterButton`) in the bottom bar left of Back, visible on Scan only; the no-camera `Border` goes; the Scan hint without a camera is "No camera here: press Scan later and scan on a phone.".
- Show thresholds and phone layout: Decisions 22 and 23.

- [ ] **Step 1: Write the failing tests**

```csharp
// ScanPageTests
[AvaloniaFact] Scan_step_one_puts_the_camera_before_capture_and_folds_more_settings
    // ScanView in a 1400x900 window: Top of ModeBox < CameraBox < Guidance < CaptureButton < ViewsList < ComputeButton
    Assert.False(moreSettings.IsExpanded);
// ShowTests
[AvaloniaFact] Timeline_properties_show_the_track_then_the_clip_then_the_effect
    // clip selected: Top of TrackHeading < TrackName < the Masks expander < ClipHeading < the effect title; the Track part shows no title
[AvaloniaFact] Scenes_and_clip_groups_start_folded                 // both Expanders IsExpanded == false (SectionMemory reset first)
[AvaloniaFact] At_1100_wide_properties_stay_docked_and_effects_fold
    // MainView 1100x760 on Show: RightPanel.IsVisible, its Bounds.Width == 320, LeftPanel not visible;
    // LeftOpen = true → LeftPanel visible over the middle and RightPanel still visible (Review Focus)
[AvaloniaFact] Below_760_both_panels_fold                          // MainView 860x760: neither panel visible, both ToggleButton.panel visible
// ShellViewTests (MainView 390x844 over fakes)
[AvaloniaFact] On_a_phone_the_scan_steps_stack_in_one_column
    // Scan: Side.Bounds.Bottom <= Pictures.Bounds.Top, Pictures.Bounds.Width > 300
    // Correct with Correction.IsPlacing and a CameraImage (fake): Side above Placing above the 3D view, Placing.Bounds.Width > 300 (Review Focus)
    // wizard Lights with one device: its Test colors button's Bounds.Right <= 390
// SetupWizardTests
[AvaloniaFact] Wizard_rows_keep_their_buttons_near_the_name        // 1400 wide: Test colors Bounds.Right <= 920
[Fact] Without_a_camera_the_scan_hint_says_scan_later              // Hint == "No camera here: press Scan later and scan on a phone."
[AvaloniaTheory, InlineData("show-1100"), InlineData("show-860"), InlineData("scan-step1"), InlineData("properties"),
               InlineData("phone-scan"), InlineData("phone-correct"), InlineData("phone-wizard")]
Screenshot_of_the_app_review_screens(string name)   // skip unless TestAppBuilder.Renders; TestAppBuilder.ShotPath("2026-12-22-app-review", name + ".png"); file > 10_000 bytes
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~ScanPageTests|FullyQualifiedName~ShowTests|FullyQualifiedName~ShellViewTests|FullyQualifiedName~SetupWizardTests"`
Expected: build error (`EditorPart`), then the order and layout assertions.

- [ ] **Step 3: Implement** the order above and Decisions 20–23. Widths that styles change must not stay as local values in the views (a local value beats a style).
- [ ] **Step 4: Run** `dotnet test src/LightShow.App.Tests`; build Desktop; `LIGHTSHOW_RENDER=1 dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~Screenshot"` and look at the seven new pictures and the earlier ones (nothing clipped, overlapping or stretched across the window).
- [ ] **Step 5: Commit** (pathspec) with `-m "feat(app): scan step in workflow order, track before clip, folding panels at 1000 and 760 px, one column for scan, fix, check and the wizard on a phone"`; body lists the moved or renamed controls for Task 8; then the trailer.

---

### Task 8: User guide and quick start

Items: the docs side of every rename and move in Tasks 3, 6 and 7.

**Files:**
- Modify: `docs/USER-GUIDE.md`, `docs/QUICKSTART.md`
- Test: `src/LightShow.App.Tests/TextTests.cs`

- [ ] **Step 1: Write the failing test**

```csharp
[Fact] Guide_uses_the_current_labels
    // USER-GUIDE.md and QUICKSTART.md contain none of: "Capture stop", "Remove last stop", "Unsaved stops", "2 Correct", "Step 2: Correct",
    // "Real lights off", "Place copy", "Edit group", "Preview a group", "Edit design", "Designing '", "Saved in", "Keep** (", "fw "
    // and both mention "Turn off"
```

- [ ] **Step 2: Run** `dotnet test src/LightShow.App.Tests --filter Guide_uses_the_current_labels`. Expected: FAIL listing the old labels found.
- [ ] **Step 3: Update the guide** from the commit bodies of Tasks 6 and 7: camera positions are views (Capture table, "Before the first capture", Saving and drafts, Troubleshooting, the workspace file table says "camera views"); step 2 is **Fix** on the Scan screen (navigation table, section 4 headings, wizard step 5 text); the Stop … buttons; "On the real lights" in "Rules that hold everywhere"; **Turn off** in the top bar section (and that `--off <ip>` remains for a crash); Scan step 1's new order and **More settings**; the property panel order (Track, Clip, effect); clip groups vs device groups (section 5 "Groups and linked copies"); Delete effect… and Edit effect…; Meters / Percent of the installation; the phone layout in one sentence under section 1; the wizard's Scan later place and question buttons. QUICKSTART steps 3 and 4 (views, guidance above the button, "2 Fix"). Short sentences; no new screenshots in the docs.
- [ ] **Step 4: Run** `dotnet test src/LightShow.App.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** (pathspec: the two docs and `TextTests.cs`) with `-m "docs: user guide and quick start for round 10"` and the trailer.

---

## Not in this round

- A-M6 group headers as rows of their own: M; needs a header item kind in the navigation and the effect list.
- A-M11 hints on empty areas (Devices, Installations, Properties, camera box): M across four screens; no error, only blank space.
- A-M12 Packages as its own Output screen with Export/Import halves: M; a new page and navigation change.
- A-L8 phone top bar in a "Shows…" flyout: M; the phone layout of this round covers the screens, not the top bar.
- B-L4 Installations screen saving over a newer file: M; needs reload-and-merge on save, and only after a 5 s leave timeout.
- B-L6 Undo rolling back lines of sight: lines of sight are observations, not edits; undoing a placement does not make them wrong.
- C-M3 rest (LINQ, `EffectContext` and `Layer` reuse per frame): M; the per-LED arrays (the large-object-heap part) are pooled in Task 1.
- C-L1 float time over days: M; needs a time-wrapping design for scenes.
- C-L2 HTTP refresh on the frame path: one round trip every 3 s; changing the order needs the real rig to verify.
- C-L3 short-lived tokens: real firmware sends 14 400 s; the 401 path recovers otherwise.
- C-L6 library timeout of its own: the app's `HttpClient` has 5 s; only other library users meet it.
- C-L7 group copies re-serialized per frame: only with hundreds of copies of a large group.
- C-L8 keyframe binary search: no feature makes thousands of keys, and Decision 4 bounds the phase sum.
- C-L10 cancellable CPU jobs: abandoned work lights nothing and saves nothing.
- C-L11 dead code and remaining test gaps: a cleanup round of its own (the StopDecoder size check and BlobDetector tests are in Task 1).

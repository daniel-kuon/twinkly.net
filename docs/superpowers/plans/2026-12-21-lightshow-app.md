# LightShow App Implementation Plan (Plan 2 of 2)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One Avalonia app (Windows, Linux, sideloaded Android) on top of the Plan 1 libraries: device and installation management, camera scanning with correction and verification, effect/scene/timeline/group editing with live preview, music sync with latency calibration, frame-rate test tool, live output, baking with backup, and project packages.

**Architecture:** `LightShow.App` (shared Avalonia UI, MVVM with CommunityToolkit.Mvvm, no platform code) + `LightShow.App.Desktop` (FlashCap camera, desktop audio) + `LightShow.App.Android` (Camera2, Android audio). Platform services behind small interfaces registered per head (`ICameraSource`, `IAudioPlayer`, `IFilePicker`). All logic lives in view models and small services tested headless (xUnit + Avalonia.Headless for a few smoke tests). Libraries from Plan 1 are consumed unchanged except where a task says so.

**Tech Stack:** .NET 10, Avalonia 12.2.x, CommunityToolkit.Mvvm 8.4.x, FlashCap 1.14.x (desktop camera), Android Camera2 via `net10.0-android`, SoundFlow 1.4.x (audio; fallback ManagedBass if Android support fails the spike), Avalonia.Headless.XUnit for UI smoke tests.

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md` (incl. "Device and installation management", "Movie backup", "Additions, round 3").

## Global Constraints

- `net10.0` for App/Desktop/tests, `net10.0-android` for the Android head; nullable; warnings as errors (Android head may suppress platform-analyzer warnings it cannot fix, listed in its csproj).
- No logic in code-behind; view models + services only. View models never reference Avalonia controls.
- Every long operation (scan solve, analysis, bake, discovery) runs off the UI thread with progress + cancel.
- Workspace folder (default: user documents `LightShow/`, configurable): `devices.json`, `installations/<id>.json`, `shows/<name>.show.json`, `music/` analysis caches, `backup/` (MovieBackup root), `settings.json`. All writes via the Plan 1 store pattern (atomic, versioned).
- Coordinates shown/entered in the unit chosen in settings (Meters | Percent); stored values keep their own `CoordinateUnit`.
- Real lights are touched only by explicit user actions (Play, Preview, Test tool, Scan, Identify); app start never lights the string.
- Movie uploads always call `MovieBackup.RecordUploadAsync` first.
- Commit per task, pathspec, trailer `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`.

## Review Focus

1. **Lights left on / stuck in RT mode** after app close, crash, or navigating away mid-preview/scan → app shutdown and screen exits stop output and set devices off. Test in Task 8.
2. **Phone rotation during scanning** (portrait/landscape) → frames are delivered upright (rotated per sensor orientation) before decoding. Test in Task 5 with a rotated fake source.
3. **Audio device change (Bluetooth connect) mid-show** → latency offset switches to that device's saved value; unknown device uses the last calibrated value with a hint. Test in Task 10.
4. **Device unreachable / token invalidated by the Twinkly phone app** during live play → output loop reconnects with backoff and surfaces status, never throws into the UI. Test in Task 8.
5. **Opening a show created on another installation** (missing devices, different size) → loads, missing devices render nothing, a notice lists them. Test in Task 9.

---

### Task 1: App scaffold, shell, workspace, settings, Android build spike

**Files:** `src/LightShow.App/` (App.axaml, MainWindow/MainView, ShellViewModel, Workspace.cs, AppSettings.cs, Services/ServiceLocator or DI via Microsoft.Extensions.DependencyInjection), `src/LightShow.App.Desktop/`, `src/LightShow.App.Android/`, `src/LightShow.App.Tests/`; add to `src/LightShow.slnx`.
**Produces:** `Workspace` (paths, load/save of registry, installations, shows, settings), `AppSettings { CoordinateUnit DisplayUnit; Dictionary<string,double> AudioLatencyMs; string? LastInstallationId; ... }`, shell navigation: Devices · Installations · Scan · Effects · Timeline · Music · Settings. Adaptive layout: side navigation on wide screens, bottom tabs on narrow.
- [ ] Tests: Workspace round-trip (creates folder structure, loads empty, saves/loads registry + installation + settings); ShellViewModel navigation; settings unit toggle raises change.
- [ ] Desktop head runs (`dotnet run`), shows shell. Android head **builds an APK** (`dotnet build -f net10.0-android`) — if the android workload/TFM combination fails, record the exact error and the working alternative (e.g. net11.0-android) in the report; this is the spike gate for Android.
- [ ] Audio spike: tiny console or test that SoundFlow decodes an mp3/wav and reports playback position on Windows; check its docs/package for Android + Linux native assets. Decide SoundFlow vs ManagedBass; write the decision into the report.
- [ ] Commit `feat(app): scaffold, shell, workspace, settings`.

### Task 2: Devices screen + frame-rate test tool

**Produces:** DevicesViewModel (list from registry; Discover via `TwinklyDiscovery`; add by IP; rename; remove; connect/status; output mode Auto/FramesOnly; show Timing model), `DeviceSession` service (connected `ILightDevice` instances by id, reconnect with backoff), FrameRateTestViewModel: for change levels 5/25/50/100 % and solid flashes, plays `FrameRateProbe` sequences at a rate; user answers "looks correct" / "wrong"; binary search per level between 1 and 60 fps (≤ 6 steps); then `FrameCostModel.Fit`, save to `DeviceInfo.Timing`; "Identify" button blinks the device.
- [ ] Tests (VirtualDevice + fake clock): binary search converges to a scripted threshold per level; fitted model saved to registry; discovery adds new / updates address of known device keeping user name; output stops and device set off when leaving the test screen.
- [ ] Commit `feat(app): devices screen and frame-rate test tool`.

### Task 3: Installations screen

**Produces:** InstallationsViewModel: create/rename/duplicate/delete; pick devices from registry; device groups editor (name → devices); open scan; shows scan state (unscanned / scanned with N uncertain).
- [ ] Tests: duplicate copies LEDs + groups with new id; removing a device from an installation marks it "needs rescan"; groups referencing removed devices are cleaned.
- [ ] Commit `feat(app): installations screen`.

### Task 4: 3D point view control

**Produces:** `PointCloudView` (custom Avalonia control drawing with `DrawingContext`: perspective projection, orbit drag, pinch/scroll zoom, pan, depth-sorted glowing points), bindings: Positions, Colors, StatusColors mode, SelectedIndex, hit-test tap → index, optional camera frustums for stops, slice plane overlay. Units-aware axis labels.
- [ ] Tests: projection/hit-test math in a pure helper (`ViewCamera`): tap on projected point selects it; orbit keeps target; headless render smoke test with 2000 points completes < 50 ms.
- [ ] Commit `feat(app): 3D point view`.

### Task 5: Camera sources + stop capture pipeline

**Produces:** `ICameraSource` (list cameras, start/stop, frames as `GrayImage` + preview bitmap, `LockExposureAndWhiteBalance()`, `Orientation`), Desktop `FlashCapCameraSource`, Android `Camera2CameraSource` (locked AE/AWB/AF, frames rotated upright), `FakeCameraSource` (renders `SyntheticFrames` from Plan 1 for demo/tests). `StopCaptureService`: drives a device through all-on / all-off / pattern frames / all-on via `FrameRouter` (FramesOnly, hold until the camera sees the change: wait for frame-difference settle, max hold 1.5 s), collects frames into `StopCapture`, runs `StopDecoder` → `StopObservations` + drift; "retake" when drift > threshold.
- [ ] Tests: with FakeCameraSource + VirtualDevice, a stop yields observations equal to direct decoding; rotated fake source (90°) still decodes (Review Focus 2); drift over threshold flags retake; cancel mid-stop leaves device off.
- [ ] Commit `feat(app): camera sources and stop capture`.

### Task 6: Scan wizard

**Produces:** ScanViewModel: choose installation, mode (Tree 3D / Wall 2D), tree height or wall width, camera; guidance (stop k of ~8, coverage ring showing angles covered once ≥ 2 stops solved, live decoded-LED count); Solve (`Reconstructor`) → Assess (`LedAssessor`) → preview in PointCloudView with status colors and Warning text; save installation + `ScanCalibration`; "Add stop" re-solve; stop observations persisted (`installations/<id>.stops.json`) for re-solve. Demo mode uses FakeCameraSource.
- [ ] Tests (demo mode): 8 fake stops → installation saved with ≥ 80 % Measured, calibration filled; add stop re-solves; wall mode single stop → all observed Measured; rescan warning when manual corrections exist.
- [ ] Commit `feat(app): scan wizard`.

### Task 7: Correction, slice check, verification

**Produces:** CorrectionViewModel: list filtered by status; select → identify blink on the real LED; drag in view plane / nudge per axis (unit-aware) / interpolate / mark correct → Manual; undo stack; SliceCheckViewModel: axis, thickness, slider → live frame lighting LEDs inside the slice (SliceMask in display unit); VerificationViewModel: capture a verification stop → `Verifier.Verify(..., k1)` → flagged list.
- [ ] Tests: edit + undo restores position/status; slice frame lights exactly the LEDs in the slice; verification with a synthetic moved LED flags it.
- [ ] Commit `feat(app): correction, slice check, verification`.

### Task 8: Live output engine

**Produces:** `OutputEngine` (single owner of real-light output): sources = Show timeline / Scene / Preview(effect|group, loop|once) / Test patterns / Scan patterns; render with `ShowRenderer` (LiveMode=true) at the device frame budget (limiter from Plan 1 decides what is sent), music clock from `IAudioPlayer` position minus latency offset; preview overrides and restores; stop → devices off; app shutdown hook → off; reconnect with backoff on device errors (status observable).
- [ ] Tests (VirtualDevice, fake clock, fake audio clock): timeline follows audio clock incl. offset; preview once ends and restores the previous source; loop repeats; device throws → engine keeps running, status = reconnecting, recovers; dispose sets devices off (Review Focus 1, 4).
- [ ] Commit `feat(app): live output engine`.

### Task 9: Effect editor, scenes, live preview

**Produces:** EffectsViewModel: effect picker from `EffectRegistry` (families incl. Shape/Modifier), parameter editor per param (constant slider / keyframes list / music binding input+range), palette picker incl. show palettes, mask editor (slice/box/sphere with unit, height band, angle, chain range, device set, capability, device group, combine), layers list (add/remove/reorder, priority, blend, opacity, enabled); Scenes list; Preview button (loop toggle / once) on lights and/or 3D view via OutputEngine; expression editor with live `TryCompile` errors; show load notice for missing devices.
- [ ] Tests: editing a param updates preview frame; preview once/loop semantics via OutputEngine; sphere with Percent vs Meters toggle shows converted numbers but stores unit; invalid expression shows error, show still saves; opening a show with unknown devices lists them (Review Focus 5).
- [ ] Commit `feat(app): effect editor, scenes, live preview`.

### Task 10: Music + latency calibration

**Produces:** `IAudioPlayer` (load file, play/pause/seek, position, output device name, device-changed event) with SoundFlow (or ManagedBass per Task 1) desktop + Android impls; MusicViewModel: load → decode to mono → `MusicAnalyzer` (cached via `MusicAnalysisStore` keyed by file hash) → waveform/spectrum/beat view; CalibrationViewModel: alternating high/low beeps every 500 ms + devices fully on/off in sync, offset slider ±500 ms, save per output device.
- [ ] Tests (fake audio player): analysis cached on second load; calibration offset saved per device name; device change switches offset (unknown → last + hint) (Review Focus 3); `BeatsBetween` used so 15 fps playback triggers every beat.
- [ ] Commit `feat(app): music and latency calibration`.

### Task 11: Timeline + group editor

**Produces:** TimelineViewModel + view: tracks (priority, blend, opacity, mask), clips (drag, resize, snap to beats, fades), keyframe lanes per param, playhead scrub synced with audio; groups: create from selection, edit definition (own mini-timeline), place copies, overrides of exposed params, time mode (Loop/Crop/Stretch), "make independent".
- [ ] Tests: snap to nearest beat; moving a clip updates render; editing a group definition changes all copies; override only affects its copy; detach creates "… copy".
- [ ] Commit `feat(app): timeline and group editor`.

### Task 12: Bake, backup, packages

**Produces:** BakeViewModel: choose timeline range or scene + duration, fps = min(user, model-derived cap, whole number), capacity check per device (shared frame count), `MovieBackup.RecordUploadAsync` then upload per device, play; **movie slot strategy is a user decision** (see Open decisions) — implement behind `IMovieSlotPolicy` with the chosen policy; BackupViewModel: run `BackupAsync` per device (shows "not downloadable" honestly), list backed-up movies; Package export/import (`.lightshow` zip of workspace subset: installation(s), shows, analysis caches; music files optional) via `IFilePicker`.
- [ ] Tests: bake records backup before upload (order verified); capacity error message; package round-trip restores installation + show.
- [ ] Commit `feat(app): bake, backup, packages`.

### Task 13: Verification

- [ ] `dotnet build src/LightShow.slnx -warnaserror`; `dotnet test src/LightShow.slnx`; Android APK builds; desktop app launches and each screen opens (headless smoke + one real launch screenshot).
- [ ] Manual checklist for the user (cabinet rig): FPS test tool, AWW channel probe, a webcam wall-mode scan, a sphere effect preview, music + calibration.

## Open decisions (ask the user when reached)

- **Movie slots on the device** (Task 12): Twinkly can only delete all movies at once. Options: (a) LightShow keeps N slots and overwrites its own movies (needs per-movie delete support — verify on device), (b) back up + clear all + re-upload kept ones, (c) never delete (device fills up).
- **AWW channel order + green mapping**: confirm visually with the probe (manual testing phase).

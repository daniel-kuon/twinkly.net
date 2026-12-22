# LightShow — 3D Christmas-tree light platform: design

Date: 2026-12-20
Branch: `feature/light-platform` (worktree, branched from `copilot/implement-api-endpoints-client` @ 3fd3c8d)

## Intent

Turn a Christmas tree wrapped in addressable Twinkly lights into a 3D display.
Scan where every LED sits in space with a handheld phone, fix what the scan got
wrong, then design layered effects (reactive and timeline-based, optionally synced
to music) that use those 3D positions, play them live, or bake them onto the
controller.

The existing repo is a starting guide: `TwinklyClient` (REST + UDP v3 frames,
auth, ~39 endpoints) and a Windows-only Avalonia 2D scanner (FlashCap capture,
base-3 RGB flash codes, brightest-blob per LED). Neither is modified; new code
lives in `src/`.

## Goals

Three parts, one .NET solution:

1. **Light control library**: drives Twinkly devices across firmware
   generations, behind a device-neutral API so other light brands can be added
   later without touching the effects or the app.
2. **Scanner app** (Windows, Linux, sideloaded Android): finds each LED's 3D
   position from a handheld, shaky phone camera walked around the tree (or a
   webcam), merges all controllers into one installation, flags uncertain LEDs,
   allows manual correction, and verifies positions with slice checks. 2D mode
   for wall installations.
3. **Effects library + player UI** (inside the same app): composable effects
   with layer priority and blend mode, reactive and timeline modes, effect
   groups with linked copies, music loading/visualization/sync, latency
   calibration, play to the real lights or a 3D preview, bake to Twinkly movies.

## Non-goals

- App store publishing (sideload APK only); iOS/macOS (may work via Avalonia, not targeted or tested).
- A background service / HTTP API: the app controls the lights directly. Nothing runs when the app is closed except baked movies.
- Live microphone input (music comes from loaded files).
- A second light-brand driver (only the abstraction that makes one possible).
- Merging separate partial scans: adding a chain means rescanning the whole tree.
- Music sync for baked movies (baked movies are silent loops).

## Anti-goals (failure even if it "works")

- Scanning that needs printed markers, a tripod, or a turntable.
- App that only really works on Windows (the current scanner's problem).
- Effects that know about Twinkly bytes/protocols.
- Rescanning the tree destroying the user's effects, groups or timelines.
- A tree that visibly lags behind the music after calibration.

## Constraints

- C# / .NET 10 (current LTS; the repo's net9.0 is out of support) for everything.
- Avalonia (latest stable) for the UI on all three platforms.
- No OpenCV / native vision libraries: Android has no OpenCvSharp runtime and
  Emgu CV's Android build needs a GPL/commercial license. Vision is plain C#;
  linear algebra via MathNet.Numerics.
- Phone and controllers on the same Wi-Fi. Live frames go over UDP (port 7777),
  control over the Twinkly HTTP API.
- Twinkly hardware limits: realistic live frame rate roughly 15–30 fps
  (device-dependent), limited movie memory, real-time mode times out if frames stop.

## Approaches considered

- **A. One Avalonia app, pure C# vision, LED-ID multi-view reconstruction — chosen.**
  Single codebase for all platforms; one small per-platform camera adapter; the
  3D solve (camera poses + LED positions) is self-written on MathNet. Trade-off:
  we own the reconstruction math. It is well-known math and gets built first,
  test-driven against synthetic trees.
- B. Same app with Emgu CV. Ready-made pose/alignment functions, but GPL/commercial
  license on Android, heavy native payload, and it still doesn't provide the
  multi-view bundle adjustment. Little gain.
- C. Browser/PWA (Blazor + browser APIs). Ruled out: browsers can't send UDP to
  the controller or call its HTTP API (CORS), so live control would need a service.
- AR tracking (ARCore) for camera poses: Android-only, second code path. Rejected.

## Platform roles (my call)

- The full app runs on every platform. Layouts adapt: scanning, correction,
  reactive play and timeline playback are designed for phone screens; the
  timeline/group editor is designed for desktop/tablet and only has to be usable
  (not comfortable) on a phone.
- A project is a folder (`installation.json`, `*.show.json`, stop captures,
  analysis caches). Moving it between devices: "Export package" / "Import
  package" as a single `.lightshow` zip through the platform file picker / share
  sheet. No sync service.

## Test rig

The user has a webcam and a Twinkly string hung on the side of a cabinet. That
exercises the real driver, live frames, 2D mode, slice check, effects and music
sync on real hardware. The 3D solve is validated on synthetic trees plus a webcam
moved by hand between stops. The device's actual model/generation is read from
its gestalt during development; protocol variants the rig can't exercise are
covered by encoding tests against xled-docs only.

## Solution layout

```
src/
  LightShow.Core/          shared model + device abstraction (part 1, brand-neutral)
  LightShow.Twinkly/       Twinkly driver (part 1)
  LightShow.Scanning/      vision + reconstruction, no UI (part 2 logic)
  LightShow.Effects/       effects engine, timeline, music analysis (part 3)
  LightShow.App/           Avalonia shared UI (scanner + editor + player)
  LightShow.App.Desktop/   Windows/Linux head (FlashCap camera)
  LightShow.App.Android/   Android head (Camera2 camera)
  LightShow.Tests/         xUnit: reconstruction on synthetic trees, engine, protocol encoding
```

Scanning and Effects are UI-free so they can be tested headless. The old
`Twinkly.Net/` folder stays untouched as reference.

## Part 1 — Light control library

### Device-neutral API (`LightShow.Core`)

- `ILightDevice`: `Id`, `Name`, `PixelCount`, `ColorFormat` (Rgb / Rgbw / Aww),
  `Capabilities` (realtime, movie upload, max movie frames for a given pixel
  count, recommended max fps), `ConnectAsync`, `SendFrameAsync(ReadOnlySpan<Rgb>)`,
  `UploadMovieAsync(frames, fps)`, `PlayMovieAsync`, `SetOffAsync`, `IdentifyAsync`
  (blink).
- Frames are always linear RGB floats or bytes at this boundary; the driver
  converts to the device format (RGBW: white = min(r,g,b) extraction; AWW: best
  approximation). Effects never see device formats.
- `IDeviceDiscovery`: finds devices on the LAN.
- `VirtualDevice`: in-memory device that records frames; used by tests and by
  the 3D preview path.
- `Installation`: list of devices + list of LEDs. Each LED has a global index,
  `(DeviceId, LocalIndex)`, position (x, y, z), status
  (`Measured` / `Uncertain` / `Interpolated` / `Manual`), confidence 0–1, and
  observation count. Coordinate system: origin at tree base center, +Y up,
  units in meters scaled by user-entered tree height (default 2.0 m). 2D mode: z = 0.
- `FrameRouter`: splits one global frame (all LEDs of the installation) into
  per-device frames and sends them in parallel.

### Twinkly driver (`LightShow.Twinkly`)

- Port auth, DTOs and UDP sending from the existing `TwinklyClient`.
- **Firmware generations:** on connect, read gestalt + firmware version and pick
  a protocol profile: real-time UDP frame format (v1 single packet / v2 / v3
  fragmented — current code only does v3), movie upload flow (legacy
  `led/movie/full` vs newer `movies` endpoints), and color format. Exact
  version cut-offs from the community xled-docs reference.
- Discovery: Twinkly UDP broadcast discovery on port 5555.
- Frame pacing: per-device `MinTimeBetweenFrames`, adjustable in the app.
- Keep the real-time session alive while playing (resend frames / re-enter RT mode on timeout).

## Part 2 — Scanner

### Scan flow (3D, tree)

1. Connect/discover all controllers; they form one installation.
2. User walks around the tree, stopping at ~6–10 positions ("stops"), holding
   the phone roughly still for a few seconds at each. The app guides: stop
   count, coverage around the tree, "too shaky, retake" warnings.
3. At each stop the app plays a pattern sequence and captures frames:
   - all-on reference frame (at start and end, to measure drift);
   - binary on/off code frames: each LED gets a code word of
     ceil(log2 N) + parity/check bits, chosen with minimum Hamming distance
     ≥ 3 and balanced on/off so every LED is seen in several frames;
   - all-off frame for background.
   **My call:** binary on/off instead of the existing base-3 RGB codes, because
   phone auto white balance makes color unreliable. Builder may test the RGB
   variant as a speed-up (fewer frames) if it decodes reliably.
4. Camera exposure, focus and white balance are locked for the duration of a stop
   (Android Camera2 supports this; desktop as far as FlashCap allows).
5. Pattern frames are held long enough for the camera to see them (sync by
   detecting the change, not by timing assumptions).

### Per-stop image processing

- Detect blobs in the all-on frame (threshold over all-off background, cluster
  centers — reuse ideas from existing `ClusterFinder` / `ChannelProcessor`).
- **Shake compensation:** align every pattern frame to the all-on reference
  using the blob positions themselves (lit blobs in a pattern frame are a subset
  of reference blobs → robust similarity/homography fit with RANSAC). No feature
  detector needed.
- Read each blob's on/off sequence → decode LED ID; reject blobs whose code
  doesn't decode (reflections, merged LEDs). Result per stop: `{ledId → pixel, quality}`.
- If drift between start/end reference exceeds a threshold, ask to retake the stop.

### 3D reconstruction (`LightShow.Scanning`)

- LED IDs give exact correspondences across stops — no image matching.
- Camera model: pinhole, principal point at image center, one unknown focal
  length shared by all stops (same phone, fixed zoom), optional radial k1.
  Initial focal guess from the camera's reported field of view.
- Init from the stop pair with most shared LEDs and wide enough angle
  (fundamental/essential matrix, RANSAC), triangulate, add remaining stops by
  PnP, then bundle adjustment (Levenberg–Marquardt with Schur complement over
  points) with a robust loss.
- Orientation: up = average camera "up" vector (people hold phones level),
  cross-checked with the tree's long axis. Origin = base center of the LED cloud.
  Scale = user-entered tree height.
- **Uncertainty per LED:** observation count, reprojection residual,
  triangulation angle → confidence and status. Seen from only one stop or
  inconsistent → `Uncertain`.
- **String-order check:** LEDs on a chain are physically adjacent; an LED far
  from its chain neighbors compared to typical spacing is flagged `Uncertain`.
- **Missing LEDs** (never decoded): position interpolated between nearest measured
  chain neighbors, status `Interpolated`.
- "Add stop" re-runs the solve with an extra view — the main fix for uncertain areas.

### 2D mode (wall)

One stop (or several from about the same viewpoint, averaged); image coordinates
mapped onto a plane, z = 0, scaled by user-entered width. Assumes the camera faces
the wall roughly straight on.

### Correction UI

- 3D point view colored by status/confidence; list filterable by status.
- Select an LED (tap in 3D or list) → it blinks on the real tree.
- Drag in the view's screen plane, nudge per axis, "interpolate from neighbors",
  "mark as correct". Corrected LEDs become `Manual`.
- Undo for corrections.

### Slice check

- **Manual:** choose axis X/Y/Z, slice thickness, slider moves the slice through
  the tree; LEDs inside the slice light up live. A light visibly outside the
  plane is misplaced → tap it in 3D to fix.
- **Automatic (my call on how):** a *verification stop* — capture from a new
  viewpoint not used in the solve, locate the camera via PnP on the known
  positions, compare every LED's detected pixel with its predicted pixel, flag
  mismatches as `Uncertain`. This catches everything a slice sweep would,
  per LED, in one stop. The app can also run the slice sweep while the camera
  watches and show lit-where-not-expected pixels as a visual overlay.

### Rescan safety

Effects reference LEDs by 3D position (masks, regions, math) or by stable
`(DeviceId, LocalIndex)` / device-relative chain ranges — never by a global index,
which shifts when chains are added or reordered. So after a rescan every saved
reference still hits the same physical LEDs, and position-based effects simply
adapt to the new positions. Manual corrections are lost on full rescan; the user
is warned. (My call.)

## Part 3 — Effects, player and music

### Engine model (`LightShow.Effects`)

- Each frame at time t, every layer renders into a buffer of RGBA floats (one
  per LED; alpha = coverage), given an `EffectContext`: t, dt, LED positions
  (meters and normalized 0–1 to bounding box), cylindrical coords (radius,
  angle, height), chain order, music features at t, seeded RNG.
- **Layers** are ordered by priority. Blend modes: `Replace` (alpha-over) and
  `Add`; each layer has opacity. (Multiply/Max can be added later if wanted.)
- **Masks:** any layer can be limited to a region (slice, box, sphere, cone,
  height band, angle sector, chain range) or to a **device selection**:
  - `DeviceSetMask`: an explicit set of device ids.
  - `DeviceCapabilityMask`: devices matching a capability filter, e.g. "has a real
    white channel" (RGBW or AWW), "full color" (RGB/RGBW). It is resolved against
    the installation at render time, so a show keeps working on another
    installation.
  - Example (user's): white light only on devices with real white LEDs.
  - Masks combine (all must pass), so "top half of the tree, white-capable
    devices only" works. (Added 2026-12-20 at the user's request.)
- **Modifiers** take the composite of the layers below them (or a chosen source
  layer/group) and transform it over time:
  - `Fade/Trail`: buffer = max(input, previous × decay).
  - `Gravity/Fall`: lit LEDs emit particles that fall (velocity, acceleration,
    bounce at floor) and splat onto nearby LEDs (k-nearest neighbors in 3D).
  - `Drift`: same particle mechanism, constant direction or rotation around the trunk.
  - `Spread/Blur`: diffuse light to 3D neighbors.
- All effects are deterministic given seed + time inputs (so preview, live and bake match).
  Stateful modifiers (trail, gravity, drift, spread) run on a fixed internal
  simulation step (e.g. 60 Hz) independent of output fps; seeking on the timeline
  re-simulates from the start of the affected clip (clips are short, so this is
  cheap; add state checkpoints only if it proves slow). (My call.)

### Effect catalog

Math:
- `Expression`: user formula for r,g,b or h,s,v from x, y, z, r, angle, h, t,
  index, bass, mid, treble, level, beat. Compiled to delegates (not interpreted
  per LED).
- Presets: plane sweep, spiral/helix around trunk, rainbow rotate by angle,
  expanding sphere/shell pulse, ripples, 3D noise (aurora/plasma), fire (noise
  rising, height-based palette), color wheel by angle, rotating lighthouse beam,
  height gradient.

Random:
- Sparkle (random LEDs light and decay), random fill (light random until full,
  then clear), confetti (random colors), meteors (random start, falling with
  trail), fireworks (sphere burst from a random point).

Classic / other:
- Solid color, chase along chain order, snowfall, rain, twinkle (slow random
  brightness), strobe.

Music-oriented:
- Beat pulse (flash on beat), spectrum by height (bass bottom → treble top),
  VU fill (fills tree from bottom by loudness), beat-triggered bursts.

Shared: named color palettes usable by any effect.

### Parameters and music binding

Every effect parameter is one of: constant, keyframed (timeline), or bound to a
music input (bass / mid / treble / loudness / beat pulse / onset) with range
mapping and smoothing. Beat/onset events can trigger one-shot effects.

### Groups (linked copies)

- A group is a reusable definition: a layer stack of effects (and nested groups)
  with chosen parameters exposed.
- Copies are instances that reference the definition; each instance may override
  exposed parameters (e.g. color, speed) plus its own start/length/fade on the
  timeline.
- Editing the definition updates every copy. "Make independent" detaches a copy
  into its own definition.
- Groups work in both reactive and timeline mode.
- A definition has its own internal mini-timeline (length L, its own clips and
  keyframes). A copy longer than L loops it, a shorter copy crops it; per copy
  a "stretch" option time-scales instead. An overridden exposed parameter
  replaces the definition's value or keyframes for that copy entirely. (My call.)

### Reactive mode

A "scene" is a layer stack. Play scenes live, switch manually or auto-cycle, with
parameters bound to the currently playing song's features.

### Timeline mode

- Tracks (each track = a layer with priority and blend mode), clips (effect or
  group instance) with start, duration, fade in/out, parameter keyframes.
- Waveform + spectrum view with detected beats; playhead, scrub, zoom, snap to
  beats; one music file per timeline.

### Music

- Load mp3 / wav / ogg (flac nice-to-have). Cross-platform decode + playback
  with accurate playback-position query — library choice left to the builder
  (must run on Windows, Linux, Android; e.g. a miniaudio-based .NET library or
  ManagedBass). NAudio is out (Windows-only).
- Offline analysis on load, cached next to the project: mono mix, STFT, band
  energies (bass ~20–150 Hz, mid ~150 Hz–2 kHz, treble 2 kHz+), RMS loudness,
  spectral-flux onsets, tempo + beat grid.
- Visualization: waveform, spectrum, beat markers on the timeline; live meters
  in reactive mode.

### Latency calibration

Calibration mode: speakers play alternating high/low beeps (e.g. every 500 ms);
the tree switches fully on/off at the same moments. The user drags an offset
slider until light and sound line up. Offset saved per audio output device
(phone speaker, Bluetooth, PC audio differ). Render time = audio position −
offset (sign handled by the slider).

### Outputs

- **Live:** engine → `FrameRouter` → devices over UDP at configured fps.
- **Preview:** same frames rendered in the 3D view (rotatable point cloud with
  glow, dark background). Same renderer as the scanner view. Live and preview
  can run together.
- **Bake:** render a scene or timeline range at chosen fps into frames, check
  against device movie capacity (frames × pixels), upload as Twinkly movie per
  device, optionally add to the device playlist. No music.
  With several controllers: all movies share one frame count and fps that fits
  the smallest device's capacity, and bake configures the devices' sync group
  (Twinkly master/slave sync) so they loop together. If a firmware can't sync,
  the app says so before baking. (My call.)

## Device and installation management (added 2026-12-20, user request)

- **Device registry:** every known controller the user has added or discovered,
  with its id (MAC), driver, address, a user-given name, its pixel count, color
  format and capabilities. The user can rename a device, update its address and
  remove it. Persisted app-wide (`devices.json`).
- **Installations** are named groups of registry devices with their scan, for
  example "Christmas tree" or "Window wall". A device may belong to several
  installations. The user can create, rename, duplicate and delete them, and
  pick which devices belong to one. Changing an installation's devices means a
  rescan, as before.
- Shows are not bound to one installation. They reference LEDs by position, by
  `LedRef` or through device masks, so a show plays on any installation. Missing
  devices just render nothing.
- Masks can also select **named device groups** within an installation (e.g.
  "left side", "white-capable"), stored with the installation. (My call: this
  extends "manage installations (devices grouped)" to sub-groups usable by effects.)

## Movie backup (added 2026-12-20, user request)

Back up the movies already stored on the controllers to the PC, skipping any
movie that is already saved in that exact version.

- "Same version" = same content: SHA-256 over the raw frame bytes plus the
  playback-relevant metadata (fps, LEDs per frame, frame count, byte format).
  A rename on the device does not create a new copy; the new name is recorded as
  an alias. A changed movie (even one frame) gets a new entry. (My call.)
- Store is content-addressed and shared across devices: `<backup root>/movies/
  <sha256>.bin` + `<sha256>.json` (metadata), plus `index.json` with one entry per
  (device, movie) sighting: device id/name, movie name/id on the device, hash,
  first/last seen. Writes are atomic; the hash is re-checked after writing. (My call.)
- Device-neutral: `IMovieStorage` (list + download) in Core, implemented by the
  Twinkly driver; the backup logic lives in Core and never touches device bytes
  beyond storing them verbatim. (My call.)
- Restore is not part of this request; the stored raw bytes + metadata are kept in
  a form that a later "restore" can upload unchanged. Backup also enables a safe
  bake strategy later (back up, clear, upload, restore) for the open
  "movies pile up on the device" question.
- What the firmware allows to download must be verified on the real device; if a
  firmware cannot export individual movies, backup does what it can and reports
  the rest instead of failing.

## Additions, round 3 (2026-12-20, user requests)

### Shapes placed in the installation
- `SphereEffect`: a sphere placed in the installation (center x/y/z, radius, color
  or palette, solid or shell, edge softness). The engine lights the LEDs inside
  (soft edge = falloff by distance). Every parameter can be constant, keyframed or
  music-bound, so spheres can move, grow and pulse. Several spheres = several
  layers or a group. (My call: one sphere per effect; other shapes later.)

### Units: meters or percent
- Positions and sizes in shapes and spatial masks carry a unit: `Meters` (physical,
  from the scan) or `Percent` (of the installation's bounding box, portable across
  installations). The app has a global toggle for how coordinates are shown and
  entered; switching converts the displayed numbers, stored values keep their unit.

### Fast output for uniform frames (strobe)
- Devices may offer a solid-color path (Twinkly: color mode + `led/color`), much
  cheaper for the controller than a full real-time frame.
- Output stage, per device: when a frame is uniform (all LEDs of that device the
  same color), send it via the solid-color path; stay in color mode while uniform
  frames continue; switch back to real-time frames when not. Setting per device:
  `Auto` (default) or `FramesOnly`. Strobe and solid flashes benefit automatically.

### Frame-rate test tool and frame limiter
- The user's model: the controller needs time per frame that grows with the number
  of LEDs that change. Cost model per device: `time = Base + PerChangedLed × changed`
  (+ mode-switch cost for the solid-color path).
- Test tool (app, visual): plays test sequences at increasing frame rates for
  several change levels (e.g. 5 %, 25 %, 50 %, 100 % of LEDs) and for solid-color
  flashes. The user marks the highest rate that still looks correct for each level;
  the app fits Base and PerChangedLed and stores them with the device.
- Frame limiter in the output stage: counts changed LEDs against the last frame
  actually sent, waits until the modelled time has passed, and if a newer frame
  arrives meanwhile, sends only the newest (show time never slows down, so music
  stays in sync). Bake caps movie fps from the same model.

### Live preview in the editor
- The currently selected effect or group can be previewed on the real lights
  and/or the 3D view, either looping endlessly or once per Preview press. While a
  preview runs it replaces the normal show output; stopping it restores the show.

### Movie backup at upload
- Since the controller cannot export movies, every movie LightShow uploads is
  saved to the backup store first (same hash dedup), so it can be restored.

## Additions, round 4 (2026-12-21, user request): filling scan gaps

### Fill gaps (automatic)
- After a scan, LEDs without a measured position (Interpolated / Uncertain without
  observations) are lit ONE AT A TIME at full brightness while the camera watches.
  With a single LED lit there is no code to decode, so merging/reflection/bit errors
  cannot assign a wrong id; the brightest compact blob in a dark-vs-lit difference is
  taken, ambiguous results (two similar blobs, nothing found) are left for manual
  placement.
- Anchors: between flashes, a few already-measured LEDs spread over the image are
  flashed (or the all-known frame) to check the camera has not moved; a 2D similarity
  (wall) or PnP pose (tree, using known 3D positions + calibration) corrects small
  moves; a large move stops the pass with a message.
- Wall mode: the found pixel maps directly to a position (same mapping as Solve2D).
  Tree mode: per stop, the gap pass adds observations for the missing LEDs to that
  stop (pose from the known LEDs); an LED seen in ≥ 2 stops is triangulated, an LED
  seen in one stop is placed on its camera ray at the depth interpolated from its
  chain neighbours (status Uncertain).
### Click to place (manual)
- On the Correct page: select an unplaced LED → it blinks on the real string while the
  live camera view is shown (or a frozen frame with the LED lit); the user clicks on the
  LED in the image. Wall: the click is the position. Tree: click it from two camera
  positions (triangulate), or once (depth from chain neighbours, Uncertain). Placed LEDs
  become Manual; undoable.

## Persistence

JSON (System.Text.Json, polymorphic effect types):
- `devices.json`: the device registry.
- `installation.json`: devices (address, type, generation), LEDs (positions,
  status, confidence), scan metadata (stops, focal length, tree height).
- `*.show.json`: palettes, group definitions, scenes, timelines (music file path +
  hash), per-audio-device latency offsets kept in app settings.
- Stop captures (decoded observations, not raw video) saved so the solve can be
  rerun or extended with "add stop".

## Build order

Each step leaves something usable:

1. Core + Twinkly driver (generation detection, discovery) + virtual device.
2. Reconstruction math, test-driven on synthetic trees (spiral chain on a cone,
   noise, occlusion, simulated shaky cameras) — riskiest part, first.
3. Scanner app on desktop (webcam): capture, decode, solve, 3D view.
4. Android head: camera adapter with locked exposure, sideload APK.
5. Correction UI, uncertainty display, slice check (manual), verification stop.
6. Effects engine + catalog + reactive mode + preview.
7. Music load/analysis/visualization + latency calibration.
8. Timeline + groups.
9. Bake to Twinkly movies.

## Decided by the user

- Christmas tree, walked around with a phone; 2D mode for walls.
- App-only control (library, no service); baking effects to the controller.
- One scan covers all controllers; adding a chain = full rescan.
- Latency calibration via alternating beeps + on/off lights, saved.
- Manual slice check with axis + slider, plus an automated check.
- Both reactive and timeline effects.
- Groups with copies that are edited together.
- Approach A (Avalonia, pure C#).

## My calls (correct if wrong)

- Name `LightShow`, new code in `src/`, old code left as reference.
- .NET 10, latest Avalonia.
- "API versions" = Twinkly firmware generations.
- Binary on/off scan codes instead of RGB codes.
- Automated check = verification stop (+ optional visual slice sweep).
- Blend modes limited to Replace and Add for now.
- Platform roles and `.lightshow` package export/import (see Platform roles).
- Stable LED references, fixed-step modifiers, synced multi-controller bake,
  group mini-timelines (marked in their sections).
- Coordinates in meters from user-entered tree height, +Y up, origin at base center.

## Left to the builder

- Audio library choice (subject to the platform requirement).
- Exact Twinkly firmware cut-offs and protocol details (xled-docs).
- Expression compilation method.
- Code-word construction details, thresholds, frame hold times, stop guidance UX.
- 3D view rendering technique (Avalonia drawing vs OpenGL control), as long as it
  handles a few thousand glowing points smoothly on a phone.
- Project/solution structure beyond the layout above.

## Additions round 6 (2026-12-21): presets, positioning, easing, balls

User requests: effect presets (done, commit 2d32b3d); position effects on the simulated lights; a wall
(2D) installation shown flat, no rotation, zoomed only to fit; positions driven by expressions or by keyframes
with transitions (hard cut, linear, Bezier); clicking an effect in the list plays it on the real lights before it
is dragged to the timeline; mouse tilt wheel moves the playhead (primary wheel keeps scrolling the view); a ball
effect with several balls, each with size, color, position, inner radius (hole), all changeable over time;
modifiers like gravity apply on top (the existing modifier layers, user's choice).

Decisions (user): Bezier = ease presets per keyframe (Hard cut, Linear, Ease in, Ease out, Ease in-out).
Click preview runs while the effect list has focus; clicking the playhead or a timeline clip (list loses focus)
ends it and the screen's own output takes over again.

Decisions (mine):
- Easing belongs to a keyframe and shapes the segment from it to the next key. Ease curves are the CSS
  cubic-bezier presets (ease-in 0.42,0,1,1; ease-out 0,0,0.58,1; ease-in-out 0.42,0,0.58,1). Old files: Linear.
- An expression parameter is a fourth parameter kind beside constant, keyframes and music: one formula over
  t (seconds since the clip/layer start) and the music values (bass, mid, treble, level, beat); per-LED
  variables are 0 there. A bad formula gives 0 and shows its error, like expression effects.
- The center of Sphere Pulse, Ripples and Beat Burst becomes parameters x, y, z (share of the bounding box), so
  it can be keyframed, follow the music or a formula. Old shows with a stored Center still load.
- New effect **Balls** (family Shape): any number of balls; per ball a color and parameters x, y, z, radius,
  inner (radius of the hole, 0 = solid), softness, brightness, in the effect's unit (percent or meters, like
  Sphere). Overlapping balls: the brightest wins per channel. Sphere stays for old shows.
- Placing on the view: the selected layer's or clip's position parameters show as handles in the 3D/2D view;
  drag a handle to move it (2D: on the wall plane; 3D: in the screen plane at the handle's depth). A constant
  parameter changes its value; a keyframed one gets a key at the playhead (Timeline) or updates the key at the
  preview time (Effects); a formula or music parameter cannot be dragged (the status says why).
- Wall installations (Mode Wall2D): the view looks straight at the wall, no orbit; it fits the wall on load and
  resize, wheel zoom and right-drag pan stay.
- Tilt wheel step: one beat when the timeline has beats and snapping is on, else 0.25 s per notch.

## Additions round 7 (2026-12-22): UI restructure

User's words: "features are spread out. Like the correction of the scan being on a different tab. Or the music
selection. Or the effects tab being separate from the time line, check the whole structure. Add help tooltips to
explain how fields or features work, do not spread a text description over the whole width like the explanation of
the timeline. Add formatting to text. Also check how the display of effect properties can be improved."
After seeing sketches A (merged Show screen) and B (Effects separate) the user chose **A, merged**, and added: "Put the
play pause button next to the timeline and add controls to step forward backward by frame".

### Approaches
- A (chosen): one Show screen = effect list + scenes/groups left, 3D/2D view centre-top, music strip + timeline
  centre-bottom with the transport, property panel right. Music tab removed.
- B: keep Effects and Timeline as two screens with a shared top bar. Rejected by the user.
- Full rewrite of both view models into one: rejected (my call) — the two view models are tested and work; the new
  screen composes them, shared state moves up.

### Decided by the user
- Merged Show screen (sketch A). Transport (play/pause) sits next to the timeline, not in the top bar.
- Buttons to step one frame back and forward.
- Help as "?" tooltips beside fields; no long full-width paragraphs; formatted text.
- Scan, Correct (and the automatic/slice Check) on one screen (sketch accepted with A).

### Structure
- Navigation groups: Setup (Devices, Installations), Scan (Scan), Show (Show), Output (Bake, Backup), Settings.
  Correct, Effects, Timeline and Music disappear as separate entries.
- One top bar above every page: Installation picker (one shared selection for all pages), Show picker with
  Save / Open / New (shown on Show, Bake), Undo / Redo (Show), Lights on/off state. Pages lose their own copies.
- Show screen:
  - Left: Effects library (presets first, click = preview on lights, drag = onto a track), Scenes (a scene = layer
    stack; selecting one edits it: its layers list appears above the property panel and the view loops it — the old
    Effects screen behaviour), Groups.
  - Centre top: 3D / flat wall view with position handles.
  - Centre bottom: music strip (song name, waveform, Music… flyout with open / no music, volume, latency calibration,
    live bass/mid/treble/beat meters), then the transport row directly above the lanes:
    `|◀` to start, `◀|` one frame back, `▶ / ❚❚` play/pause, `|▶` one frame forward, `■` stop (lights off),
    time as m:ss.ff plus frame number, snap, loop. Then the lanes.
  - Right: property panel of the selected clip or layer.
- Frame step: one frame = 1 / the show's frame rate (the timeline's Fps). Stepping pauses playback, moves the
  playhead by exactly one frame (clamped 0..Length) and, when output is on, the lights hold that frame. Keyboard:
  Space play/pause, Left/Right one frame, Shift+Left/Right one beat (or 1 s without beats) — when the lanes or the
  transport have focus (not inside a text box).
- Scan screen: step buttons 1 Scan · 2 Correct · 3 Check on one page sharing one point cloud and one installation;
  the Correct and Check content are today's Correction screen parts; Fill gaps appears once.
- Output: Bake page keeps baking; Movie backup becomes its own Backup page; Packages (import/export) move to Settings.
- Music: the Music page is gone; its parts live in the Music… flyout; "Play with lights" is the Show transport.

### Help and text
- Shared styles in App.axaml: page title, section heading, field label, hint (secondary colour, max width 420),
  warning box (amber, max width 460), error, value + unit (unit in secondary colour), monospace for formulas.
  Per-view copies of h/hint/error are removed.
- A reusable help marker "?" (small circle) with a ToolTip (shows on hover and on tap/press for touch), max width
  320, supports bold runs. Every non-obvious field gets one; the long paragraphs listed in the UI audit become tooltips
  (TimelineView lanes explanation becomes a "?" next to the transport with the shortcut list). Only safety warnings
  stay visible (flicker warning, bake overwrites, camera scan lights LEDs), each short.
- Copy: sentence case, short labels, units beside values not inside labels.

### Property panel
- Collapsible sections (Expander): Layer (blend, priority, opacity, white light), Color (color + swatch, palette with
  preview), Shape/Motion params of the effect, one section per ball, Position (centre params), Expression, Masks.
  Open/closed state remembered per section name for the session.
- Each param row: label + "?" | value box with unit | slider below; mode as a compact segmented control
  (= Fixed, ◆ Keys, ♫ Music, f(x) Formula) instead of a combo row.
- Keys: a mini key strip showing the keys' times as diamonds over the clip length (click a diamond selects its row),
  rows two lines (time, value+unit, easing on the first line; Remove as an icon button) so nothing overflows 360 px.
- Track vs layer: on a timeline clip, Blend/Priority/Opacity are the track's and the section says so ("Track: Base").

### Must keep working
- Everything the replaced screens could do (each control finds a new home; nothing dropped silently), the existing
  tests (adapted to the new places), autosave/undo/dirty, lights-off guarantees, de-DE number entry, Android head
  (narrow window: left/right panels collapse behind buttons — basic, not polished).

## Additions round 8 (2026-12-22): designed effects, expression editor

User's words: "let me save presets as effects. These can be configured on a separate screen or popup. A preset can
have defined parameters that can be used in its expressions. When using the presets the user can set the parameters
except for the properties. Add syntax highlighting and autocomplete to the text boxes where expression can be used.
Auto show completions and allow ctrl space to show a list of all available parameters with description".
User accepted my picks: a designed effect is a **layer stack** (several effects + modifiers), uses are **linked**
(editing the design updates every use, like groups), parameter types are **number, color and palette**.

- Designed effect: name, description, family "My effects", a layer stack, and a list of defined parameters
  (name — identifier, unique; label; description; type number/color/palette; default; number: min, max, unit, step).
  Stored in the show (like groups) and exportable/importable through packages; listed in the effect library.
- Editing: an Effect designer (page section of the Show screen or a popup window — builder's call) shows the layer
  stack, the property panel of the selected layer, a parameter list editor and a live loop on the view/lights.
- Inner expressions and formula params may use the defined parameters by name; a number parameter is a float, a
  color parameter is usable as `name.r/.g/.b`, a palette parameter is usable where a palette is chosen (palette
  field picks "parameter: name").
- Using it: a clip / layer of a designed effect shows only the defined parameters (with their own mode switch:
  fixed, keys, music, formula); inner properties are not editable there ("Edit design…" opens the designer).
- Saving an existing preset or a scene "as effect" creates a designed effect from it.
- Expression boxes (layer expression channels, formula params, ExposableParams): syntax highlighting (names,
  numbers, operators, functions, unknown names / errors), completion popup that opens automatically while typing a
  name, Ctrl+Space lists everything available with a one-line description: position/time variables, music inputs,
  functions, constants, the designed effect's parameters (when inside one). Enter/Tab accepts, Esc closes.
- Old shows and presets keep loading; a designed effect missing from a show renders dark and says so.

## Additions round 9 (2026-12-22): setup wizard

User's words: "Add a wizard to configure new devices that does all needed steps, scanning and correcting issues".
The user was away; every choice below is mine, with its reason.

### Intent and who it is for
- Someone with new lights (a first string on first start, or another one later) who wants them ready for a show
  without knowing the order of Devices → Installations → frame-rate test → Scan → Correct → Check. Today that order
  lives only in the user guide; the wizard walks it, checks each step's result and fixes what can be fixed
  automatically. Experts keep the separate screens; nothing there changes behaviour.

### Steps
One page, a step bar (display only) and **Back · Next** at the bottom, **Cancel** at the left.
1. **Lights**: searches the network once on entering (no LED lights for a search) and lists every known device with
   a tick, its name (editable), LED count, color format and firmware. New devices (in no installation) are ticked.
   **Add** by IP for networks where the search finds nothing. **Test colors** lights that string red, green, blue,
   then white (on RGBW the white channel), then off: it shows which string it is and whether the colors are right.
   Next connects every ticked device and stays (with a warning) if one does not answer or reports 0 LEDs; an
   unknown firmware is a visible note, not a stop.
2. **Installation**: a new one (name = the first ticked device's name) or an existing one (the lights are added at
   its end; a scanned one warns that it must be scanned again). Shape: **Tree (3D)** with its height or
   **Wall (2D)** with its width, in m. Next writes the installation and makes it the one every screen uses.
3. **Speed** (optional): per ticked device its frame timing and **Test…**, the existing frame-rate test in place.
   Next without testing skips it.
4. **Scan**: the Scan screen's step 1 as it is, set to the shape and size of step 2. Next saves the result if it is
   not saved yet; without a saved scan Next stays. **Scan later** ends the wizard without a scan.
5. **Fix**: an automatic check without lights (how many LEDs need a look). **Fix automatically** (one press) looks
   for the missing LEDs with the camera (Fill gaps), puts stray LEDs (uncertain or not seen and far from their
   string neighbours) between their neighbours (status Interpolated) and saves. Below, the Correct step as it is,
   for one-by-one fixes (drag, nudge, interpolate, mark as correct, click to place). Nothing to fix: the step says so.
6. **Check** (optional): the Check step as it is (tree: automatic check from a new spot; wall: slice check).
7. **Done**: what was set up (devices, installation, LEDs measured / uncertain / by hand, speed tested or not) and
   the next moves: **Open Show**, **Scan screen**, **Set up more lights**.

### Entry points
- Navigation: **New lights**, first entry of the Setup group.
- **Set up new lights…** on Devices and on Installations.
- First start (no devices and no installations): the app opens on the wizard instead of Devices.

### Back, Next, Cancel, what is saved when
- Back and Next first stop what the step lit (as between the Scan screen's steps, bounded by the same leave wait);
  the next step is usable only then. Going back keeps every result; Next on an earlier step again updates what it
  wrote (the same installation, never a second one).
- Saved at confirmed points only, each in its usual place: devices on search/Add (the device list, as Devices does:
  facts about the network, kept), the installation on Next of step 2, frame timing on the test's Fit & save, the
  scan on its Save (or Next of step 4), corrections on Fix automatically / Next / leaving. Captured but unsaved stops
  are the Scan screen's draft (offered again).
- Cancel stops the step, then: if this run created an installation it asks **Keep it** (finish later) or
  **Delete it** (also its stops); otherwise it just ends. Devices, timings and an existing installation's saved
  scan or corrections are never undone by Cancel. Cancel returns to Devices; the wizard starts again at step 1.
- Leaving the wizard by the navigation keeps its place in memory for the session; coming back continues there.
- Resuming after a restart: step 1 lists **Unfinished** installations (devices but not scanned, devices changed,
  or unsaved stops) with **Continue**, which goes straight to Scan with that installation.

### Reuse
The wizard owns no device, scan or correction logic. It drives the existing view models: `DevicesViewModel`
(search, Add, connect, the frame-rate test), `InstallationItemViewModel` (device ticks, so an existing installation
changes exactly as on the Installations screen), `ScanPageViewModel` with its `ScanViewModel` and
`CorrectionViewModel` (same instances as the Scan screen; only one page is entered at a time). New logic lives
where it also helps the other screens: the color test on devices, the firmware note, "put stray LEDs between
neighbours" on the Correct step.

### No camera
- Android: the phone is the camera; the Scan step is the handheld walk around the tree as on the Scan screen.
- Desktop with a webcam: the same with the webcam.
- No camera (a build without camera support, or none found): the Scan step says so and offers **Scan later**. Done
  then says how to go on: move the installation to the phone with a package (Settings → Packages), scan there
  (wizard: **Continue**), and move it back. Fix needs the camera only for finding missing LEDs; putting strays
  between neighbours works without one. Demo mode stays available.

### Lights safety, per step
Opening the wizard lights nothing. Lights: only **Test colors** (off afterwards; leaving the step ends it). Speed:
only the test's **Start** (Close or leaving the step switches off). Scan: only **Capture stop**. Fix: only **Fix
automatically**, Fill gaps, Find camera or "On the real lights". Check: only **Capture and check** or the slice
switch. Every step change, Cancel, leaving the page and closing the app stop what was lit and switch it off. Device
calls take the session's hardware lease as everywhere. The wizard never touches movies.

### Copy
Short labels (Lights, Installation, Speed, Scan, Fix, Check, Done); one hint line per step saying what to do; an
explanation is a "?"; warnings at most 120 characters (names cut to 40). Device names, LED counts and firmware come
from the network and are shown as text only.

## Additions round 10 (2026-12-22): whole-app review fixes

User's words: "do a whole app review again and implement needed changes". Three reviews (UX, app layer,
libraries; `.superpowers/app-review/`) were triaged: every High, the Mediums that touch lights safety, data loss,
untrusted input, freezes and flaky tests, and small visible fixes. Plan: `docs/superpowers/plans/2026-12-22-app-review.md`.

- **Scan and render speed**: blob detection is linear (a bright room no longer hangs a capture), frame alignment
  only tries nearby partners, seeking replays at most 20 s, the neighbour table and a formula speed stay fast at
  5000 LEDs and after a day of play, per-frame LED arrays are pooled. Why: freezes of minutes on a phone.
- **Scan quality**: the first and last LED of a string are checked for outliers too; a frame of another size drops
  the view instead of failing it.
- **Device input**: names, ids, LED counts, reply sizes and discovery senders from the network are checked where
  they enter (driver, device list, packages, music copies). Why: untrusted input must be sanitised and capped.
- **Lights and lease**: a late camera fix, a frame-rate test opened while leaving, a start queued behind another,
  a hung send and device calls during a bake can no longer light, hold the lease or overlap. A **Turn off** button
  in the top bar switches off what plays. Closing blocks the screen. Why: lights off after leave/Stop, one lease.
- **Data safety**: open corrections are saved when Android stops the app and on a crash; a bake renders a copy of
  the show; settings and device lists from a newer release are kept, not replaced; a screen that fails to open says so.
- **Words**: a camera position is a **view** ("Capture this view", "Stop capture"); halting running work is always
  **Stop …** and shows only while it runs; the Scan screen's step 2 is **Fix**; LEDs are named by device name and
  numbered from 1; parameters, modes and formats get readable labels; timeline groups are **clip groups**.
- **Order and layout**: Scan step 1 follows the workflow (camera before capture, advanced settings folded); the
  property panel shows track, then clip, then effect; the Show screen folds Effects at 1000 px and Properties at
  760 px; below 700 px Scan, Fix, Check and the wizard stack in one column for the phone.
- **Tests**: the flaky tests are fixed at their causes (statement order, a frame awaited, timers that outlive a
  test); screenshot tests create their folders.

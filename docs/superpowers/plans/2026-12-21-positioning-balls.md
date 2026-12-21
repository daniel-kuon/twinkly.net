# Positioning, easing, balls, click preview Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Effects can be placed and animated in space (handles on the view, keyframes with easing, formulas), a multi-ball effect, wall installations shown flat, click-to-preview on the lights, tilt wheel moves the playhead.

**Architecture:** Engine changes in `LightShow.Effects` (Keyframe easing, `ExpressionParam`, center→params, `Balls`); app changes in `LightShow.App` (param editor, `PointCloudView` flat mode + handles, preview from the effect list, lanes tilt wheel).

**Tech Stack:** .NET 10, Avalonia 12.2.2, CommunityToolkit.Mvvm, xUnit v3 (+ Avalonia.Headless in App.Tests).

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md`, section "Additions round 6".

## Global Constraints

- Build `src/LightShow.slnx` with 0 warnings; all existing tests keep passing (`dotnet test` per test project).
- Saved shows and presets from before this change load unchanged (JSON back-compat): keyframes without easing = Linear; effects with a stored `Center` keep their center.
- No real hardware in tests or while implementing (no `--scan`, no device IPs). Lights only through fakes (`VirtualDevice`, `DeviceSession` with a fake factory).
- Commit with a pathspec only (`git commit -- <paths>`); never `git add -A`; never push.
- Commit trailer: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- User-facing text: plain English, short sentences, like the existing UI strings.
- Document user-visible changes in `docs/USER-GUIDE.md` in the same task.

## Review Focus

- An old show JSON with `"Center":{"X":..,"Y":..,"Z":..}` on Ripples/SpherePulse/BeatBurst loads with that center.
- A keyframed position dragged on the view adds/updates exactly one key at the right local time; a formula/music param is not overwritten by a drag.
- An expression param with a syntax error or unknown variable never throws during render; editor shows the error.
- Wall2D installation: no orbit on drag; Tree3D keeps orbit.
- Click preview never leaves lights on after focus leaves the list or the screen is left; it must not fight a running timeline playback (Play stops the preview).

---

### Task 1: Engine — keyframe easing, expression params, center as params, Balls effect

**Files:**
- Modify: `src/LightShow.Effects/Params.cs` (Keyframe easing, `ExpressionParam`)
- Modify: `src/LightShow.Effects/Expressions/ExpressionCompiler.cs` only if needed to reuse compile/try-compile
- Modify: `src/LightShow.Effects/Catalog/MathEffects.cs` (SpherePulse, Ripples), `src/LightShow.Effects/Catalog/MusicEffects.cs` (BeatBurst)
- Create: `src/LightShow.Effects/Catalog/BallsEffect.cs`; register in `src/LightShow.Effects/EffectRegistry.cs`
- Test: `src/LightShow.Effects.Tests/` (new `EasingTests.cs`, `BallsTests.cs`, extend param/catalog tests)

**Interfaces (produces):**
- `public enum Easing { Linear, Hold, EaseIn, EaseOut, EaseInOut }`
- `public sealed record Keyframe(double Time, float Value, Easing Easing = Easing.Linear);` — easing of the segment from this key to the next. Hold = value stays until the next key's time, then jumps.
- `public static float EasingCurve.Apply(Easing e, float u)` (u 0..1 → 0..1); Ease* = CSS cubic-bezier presets (ease-in 0.42,0,1,1; ease-out 0,0,0.58,1; ease-in-out 0.42,0,0.58,1), solved for x→y (Newton with bisection fallback), exact at 0 and 1, monotonic.
- `public sealed record ExpressionParam(string Expression) : ParamValue` with JSON discriminator `"expression"`; `public string? Error { get; }` (null if it compiles); `Eval` = formula over `t` (localTime) and music bass/mid/treble/level/beat (from `c.Music`); other variables 0; returns 0 on error or non-finite result. Compiled once per instance (lazy, thread-safe enough for the renderer: the record is immutable once compiled).
- SpherePulse, Ripples, BeatBurst: center stored as params `x`, `y`, `z` (normalized 0..1, same meaning as old Center) with the old Center values as defaults. Keep a `Center` property for reading old JSON: type `Vector3?`, getter returns null (so `JsonIgnoreCondition.WhenWritingNull` skips writing it), setter writes `ConstantParam`s into x/y/z. Render reads `P("x"...)` etc.
- `public sealed class Balls : CatalogEffect` registered as `("balls", "Balls", "Shape", "Balls of light you place, size and color; each can move, grow and have a hole. Keyframe or script them.")`:
  - `public CoordinateUnit Unit { get; set; } = CoordinateUnit.Percent;`
  - `public List<Rgb> Colors { get; set; }` — one per ball; ball count = `Colors.Count`.
  - Params per ball k (1-based): `"{k}.x"`, `"{k}.y"`, `"{k}.z"`, `"{k}.radius"`, `"{k}.inner"`, `"{k}.softness"`, `"{k}.brightness"`. Defaults ball 1: x .5, y .5, z .5, radius .2, inner 0, softness .2, brightness 1, color white.
  - `public int AddBall(Rgb color)` adds params for the next ball (defaults offset so it is visible: x .3+.2·(k mod 3)), returns k; `public void RemoveBall(int k)` removes its params and color and renumbers later balls' params down.
  - Units as `SphereEffect` (`Units.ToMeters`, `Units.LengthToMeters`); alpha per ball: solid part like Sphere (softness = share of radius fading out), and inside `inner` (hole) dark with the same softness fading in; brightness multiplies alpha; per LED the result is the per-channel max over balls of color×alpha, output alpha = max alpha (so Replace/Add blending behaves like Sphere).

- [ ] Write failing tests: easing curves (0→0, 1→1, Hold steps, EaseIn(0.5) < 0.5 < EaseOut(0.5), EaseInOut symmetric ~0.5 at 0.5); KeyframeParam with mixed easings evaluates as specified; old keyframe JSON without Easing loads as Linear; ExpressionParam `"0.5 + 0.5*sin(t)"` at t=π/2 = 1, `"bass"` follows music, `"x+"` → Error set and Eval 0, unknown variable → Error; JSON round trip of ExpressionParam and Easing; old `{"$type":"ripples","Center":{"X":0.1,"Y":0.2,"Z":0.3},...}` → x/y/z params 0.1/0.2/0.3 and saving no longer writes Center; Balls: one ball lights only LEDs inside radius, a ball with inner = radius/2 leaves its middle dark, two balls of red and blue overlapping give magenta-ish per-channel max, RemoveBall(1) of two renumbers ball 2 → 1, round trip through `EffectJson.Options`, catalog test for all registered effects still passes (render with zero geometry etc.).
- [ ] Implement, run `dotnet test src/LightShow.Effects.Tests`, all pass.
- [ ] Commit `feat(effects): keyframe easing, expression parameters, movable centers, Balls effect`.

### Task 2: App — parameter editor for easing, formulas, positions and balls

**Files:**
- Modify: `src/LightShow.App/Pages/EffectEditorParts.cs` (ParamViewModel, KeyframeViewModel, LayerViewModel), `src/LightShow.App/Pages/LayerEditorView.axaml` (or wherever ParamViewModel/LayerViewModel are templated — find it), Timeline clip editor if it builds params separately (check `TimelineViewModel.BuildEditor`).
- Test: `src/LightShow.App.Tests/EffectEditorTests.cs`, `TimelineTests.cs`

**Interfaces:**
- Consumes Task 1 types.
- `ParamKind` gains `Formula`; `ParamViewModel.Formula` (string) and `ParamViewModel.FormulaError` (string?) — stores `ExpressionParam`; switching kind from Constant to Formula pre-fills the constant as text.
- `KeyframeViewModel.Easing` (Easing) — combo with labels "Hard cut", "Linear", "Ease in", "Ease out", "Ease in-out"; stored into `Keyframe`.
- Position params `x`,`y`,`z` (SpherePulse/Ripples/BeatBurst) and `{k}.x/y/z/radius/inner` (Balls) display in the user's unit (Settings: Meters/Percent) exactly like Sphere's x/y/z/radius do today (reuse that converter logic; for Balls use the effect's `Unit` like Sphere). Remove the old `CenterFields` UI (centers are now params).
- Balls in the layer/clip editor: per ball a color (R,G,B like ColorEffect's fields) plus its params grouped under "Ball k"; buttons "Add ball" and "Remove ball" (removes the selected/last ball; at least one stays).
- `public void ParamViewModel.SetAt(double localTime, float value)` — used by Task 3: Constant → sets the value; Keyframes → updates the key at that time (±1 ms) or inserts one with Linear easing; Formula/Music → returns false and changes nothing. Signature: `public bool SetAt(double localTime, float value)` (value in stored unit, not display unit).

- [ ] Failing tests: editor shows Formula kind and stores ExpressionParam; error text for a bad formula; easing choice round-trips into the effect's KeyframeParam; Balls editor add/remove ball changes `Colors.Count` and params; SetAt cases (constant, insert key, update existing key, formula refused); unit display of Ripples x in meters matches Sphere's.
- [ ] Implement; `dotnet test src/LightShow.App.Tests` passes; app builds 0 warnings.
- [ ] Update USER-GUIDE (parameters: formula kind, easing; Balls effect).
- [ ] Commit `feat(app): formula parameters, keyframe easing, Balls editor`.

### Task 3: App — flat wall view and position handles on the view

**Files:**
- Modify: `src/LightShow.App/Controls/PointCloudView.cs` (+ `ViewCamera` wherever it lives)
- Modify: `src/LightShow.App/Pages/EffectTestView.axaml(.cs)`, `EffectTestViewModel.cs`, `TimelineView.axaml`, `TimelineViewModel.cs`, and other screens that show an installation (Correct/Scan views) for flat mode
- Test: `src/LightShow.App.Tests/` (headless view tests exist — follow `PointCloudView` tests and the TimelineTests window pattern)

**Interfaces:**
- `PointCloudView.Flat` (bool StyledProperty): camera looks straight at the XY plane (+Y up, from +Z), orbit gesture disabled (left drag does nothing unless on a handle/selected point drag), the view fits all points on load/when Positions or Bounds change (zoom only as needed to fit, small margin); wheel zoom and right/middle pan stay. Screens bind `Flat` to "current installation Mode == ScanMode.Wall2D".
- `PointCloudView.Handles` (`IReadOnlyList<ViewHandle>?`) with `public readonly record struct ViewHandle(Vector3 Position, string Label, Rgb Color);` — drawn as a ring + label on top of the points.
- `PointCloudView.HandleDragCommand` (ICommand) executed with `HandleDrag(int Index, Vector3 Position, bool Start, bool End)` where Position is the new handle position in meters (flat: on the plane z = handle's z; 3D: moved in the screen plane at the handle's depth). Left press within hit radius of a handle starts a handle drag (takes precedence over orbit/selection). In flat mode a left click on empty space with exactly one handle moves that handle there.
- View models expose `Handles` for the selected layer (Effects) / selected clip (Timeline): one per position (x,y,z) of SpherePulse/Ripples/BeatBurst/Sphere, one per ball of Balls (label "Ball k", ball color), evaluated at the current preview/playhead local time; positions converted from the effect's unit to meters via `Units.ToMeters` with the installation geometry.
- Drag handling: convert back to the effect's unit and call Task 2's `ParamViewModel.SetAt(localTime, value)` for x, y, z (flat: x, y only); if any returns false set Status "This position follows a formula or the music; change it in the parameters." One drag = one undo step on the Timeline (Start/End bracket).

- [ ] Failing tests: flat view ignores orbit drag and frames the points; handle drag on flat view yields positions on the plane; VM: dragging a constant-param Ripples handle changes x/y; keyframed param on the timeline inserts a key at playhead − clip start; formula param refused with status; one undo step per drag.
- [ ] Implement; tests pass; build 0 warnings.
- [ ] Update USER-GUIDE (placing effects on the view; wall installations shown flat).
- [ ] Commit `feat(app): flat wall view and draggable effect positions`.

### Task 4: App — click preview from the effect list, tilt wheel moves the playhead

**Files:**
- Modify: `src/LightShow.App/Pages/EffectLibraryView.axaml(.cs)`, `EffectLibraryViewModel.cs`, `EffectTestViewModel.cs`, `TimelineViewModel.cs`, `src/LightShow.App/Controls/TimelineLanes.cs`
- Test: `src/LightShow.App.Tests/TimelineTests.cs`, `EffectEditorTests.cs`

**Interfaces:**
- `EffectLibraryViewModel` gets an optional `Action<EffectInfo?> preview` callback (null = stop) — called with the clicked entry when the list is clicked/selected while it has focus, and with null when the list loses keyboard focus (view: `List.LostFocus` / `IsKeyboardFocusWithin` change) or the view is detached.
- Effects and Timeline VMs implement it with their existing output path: play `info.Create()` alone as a looping scene (a modifier gets a simple Solid/Chase below it, like the demo view does) on the lights and in the 3D view, using the screen's current installation; if no installation or output cannot start, set Status and do nothing. Null → stop the preview and restore what the screen showed before (Timeline: back to holding the playhead frame if the output was on, else lights off). Starting Play on the screen ends the preview first. Leaving the screen ends it (existing deactivate hook).
- `TimelineLanes`: `PointerWheelChanged` with `e.Delta.X != 0` (tilt wheel; also Shift+wheel on platforms that map it so) moves the playhead: `Position += sign * step * |Delta.X|` where step = one beat (next/previous beat via the music analysis) when the timeline has beats and snapping is on, else 0.25 s; clamp to [0, Length]. Vertical wheel keeps scrolling, Ctrl+wheel keeps zooming.

- [ ] Failing tests: selecting an entry with preview callback starts output with that effect (fake device receives frames); focus loss → lights back to previous state (off if output was off); Play stops preview; tilt wheel moves playhead by beats with snap and by 0.25 s without; vertical wheel does not move the playhead.
- [ ] Implement; tests pass; build 0 warnings.
- [ ] Update USER-GUIDE (click preview, tilt wheel).
- [ ] Commit `feat(app): preview an effect on the lights from the list; tilt wheel moves the playhead`.

### Task 6: App — palette previews, color swatches, slider values and wheel, undo/redo on the Effects screen

User request (round 6b, screenshot of the Palette dropdown): "Add color previews for palettes (and possibly other
places where it can be used). Enable undo and redo. For all sliders application wide show the numeric value and let
me use either mouse wheel to change the value."

**Files:** find them — every `.axaml` with a `Slider` (grep), the palette `ComboBox` in the layer/clip editor and the
track/scene editors, `EffectEditorParts.cs`, `EffectTestViewModel.cs`, `EffectTestView.axaml`, `ShowDocument` and the
Timeline undo code in `TimelineViewModel.cs`; tests in `src/LightShow.App.Tests`.

**Requirements:**
- Palette dropdowns (everywhere a palette is chosen): each item and the closed box show a gradient swatch of the
  palette's stops (show palettes included, not only built-ins) left of the name.
- Colors entered as R/G/B (ColorEffect color, each Balls ball color, anywhere else R/G/B fields exist): a swatch of
  the current color beside the fields, updating live.
- Every slider in the app shows its current value as a number beside it (an editable number box where the value is
  editable, using the same display unit/rounding as now), and the mouse wheel over a slider changes its value: vertical
  wheel and tilt wheel both; one notch = the slider's SmallChange if set, else 1/100 of its range; clamp to range; the
  event is handled so the page does not scroll. Implement once (a reusable control or a class handler registered at
  startup), not per slider.
- Undo/Redo on the Effects screen (buttons + Ctrl+Z / Ctrl+Y, focus in a text box keeps its own text undo, as on the
  Timeline): covers scenes, layers (add, remove, reorder, enable, blend, opacity, priority, white light), effect
  parameters (incl. keyframes, easing, formulas, balls), masks, groups and palettes. One slider drag or one wheel burst
  = one step (coalesce changes of the same value within 0.5 s). Prefer one undo history for the open show shared by the
  Effects and Timeline screens (the show is shared via ShowDocument); if the Timeline's undo is snapshot-based, move it
  to ShowDocument so both screens use it. Opening/new show clears it. Max 50 steps like the Timeline.
- Tests: palette swatch brush built from the palette's stops; wheel on a slider changes value by the step and clamps;
  Effects-screen undo/redo of a param change, a layer add and a slider drag coalesced to one step; undo shared across
  screens if implemented that way.
- Update USER-GUIDE.
- Commit `feat(app): palette and color previews, slider values and wheel, undo on the Effects screen`.

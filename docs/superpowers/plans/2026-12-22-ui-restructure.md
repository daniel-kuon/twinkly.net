# UI restructure (round 7) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One top bar (installation, show file, undo, lights state), one Show screen (effects, scenes, groups, 3D view, music strip, transport with frame step, lanes, property panel), one Scan screen (Scan · Correct · Check), grouped navigation, Output split into Bake and Backup, help as "?" tooltips with formatted text, and a sectioned property panel.

**Architecture:** No engine or view-model rewrite. New composite page view models (`ShowViewModel`, `ScanPageViewModel`, `BackupPageViewModel`) hold the existing, tested view models (`EffectTestViewModel`, `TimelineViewModel`, `MusicViewModel`, `ScanViewModel`, `CorrectionViewModel`, `BakeViewModel`) and do for their parts what the shell does for pages: the active part is entered, the other is left (which switches its lights off). Shared state moves up: the installation selection is `AppSettings.LastInstallationId` (written by the shell from the current page's selection, read by every page on `Entered`), the show is the existing shared `ShowDocument`, the lights state is the shared `OutputEngine`.

**Tech Stack:** .NET 10, Avalonia 12.2.2 (FluentTheme), CommunityToolkit.Mvvm, xUnit v3 + Avalonia.Headless.XUnit (`src/LightShow.App.Tests`).

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md`, section "Additions round 7 (2026-12-22): UI restructure". Current state of every screen: `.superpowers/sdd/ui-audit.md`.

## Global Constraints

- No new packages. Verify with `dotnet build src/LightShow.App.Tests` (0 warnings) and `dotnet test src/LightShow.App.Tests`. Do not build `LightShow.App.Desktop`, `LightShow.App.Android` or `src/LightShow.slnx`: the user's app runs from this worktree and locks the Desktop bin.
- Compose the existing view models; their engines (playback, preview, undo, autosave, scan, correction) stay as they are. A composite adds no edit path of its own: every show edit goes through an existing command of `EffectTestViewModel`/`TimelineViewModel` (so `ShowDocument` undo, dirty and autosave keep working).
- Lights: nothing lights before an explicit press; leaving a page, switching the Show part or the Scan step stops what was lit; ■/Stop switches the lights off; a click preview from the effect list ends when the list loses focus.
- Every number box keeps `Converter={x:Static c:NumberText.*}` with `UpdateSourceTrigger=LostFocus` (de-DE: comma and point both work).
- Frame = `1 / Math.Clamp(Fps, 1, 60)` of `TimelineViewModel.Fps`. Stepping a frame pauses, moves exactly one frame, clamps to 0..Length; with the output on the lights hold that frame.
- Keyboard on the Show screen (lanes or transport focused, never inside a `TextBox`): Space play/pause, Left/Right one frame, Shift+Left/Right one beat (1 s without beats), Esc clears the loop selection, Ctrl+Z / Ctrl+Y undo/redo.
- Copy: sentence case, short labels, units beside values (`TextBlock.unit`), not in labels. Help is a "?" (`c:Help`, tooltip max width 320, `**bold**` runs). Visible paragraphs only for safety warnings (`Border.warning`, at most 120 characters each): flicker warning, delete-all-movies warning, scan flashes the lights.
- Styles live only in `App.axaml` (classes from Task 1); views keep no copies of `h`/`hint`/`error`.
- Tests: existing tests are adapted to the new places. A test that is removed is named in its task together with the test that now covers it.
- No hardware: `VirtualDevice`, fake `DeviceSession` factories and fake players only.
- Commit with a pathspec only (`git add <paths>` then `git commit -m ... -- <paths>`); never `git add -A`; never push. Trailer: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

- Switching Show part (scene ↔ timeline) or Scan step while the other one has the lights on (scene playing, timeline playing or holding a frame, layer preview, library click preview, correction blink, slice): the old part's lights are off before the new part can start, and two parts never drive the engine at once. Pinned by Task 3 `Switching_parts_switches_off_what_the_other_part_lit` and Task 5 `Going_to_scan_ends_the_correction_lights_and_leaving_check_ends_the_slice`.
- Keys typed into the show name, a number box or the effect search on the Show screen: Space, arrows and Esc belong to the text box, the playhead does not move. Pinned by Task 3 `Show_keys_move_the_playhead_only_outside_text_boxes`.
- Frame step at the ends and while playing: at 0 back stays 0, at Length forward stays Length, playing pauses, output on holds the frame, output off stays off. Pinned by Task 2 `A_frame_step_pauses_moves_one_frame_and_the_lights_hold_it` and `Frame_steps_stop_at_the_ends_and_start_no_output`.
- Undo in one Show part while the other part's lists show the objects undo replaced (scene list, groups): no edit may land on a stale object. Pinned by Task 3 `Undo_in_one_part_refreshes_the_other`.
- The shared installation is deleted on the Installations page, or the Scan page refuses the change (capture running / unsaved stops): pages fall back to the first installation, the top bar shows what the page really has. Pinned by Task 1 `Pick_prefers_the_shared_selection_then_the_current_then_the_first` and `The_installation_picked_in_the_top_bar_is_the_one_every_screen_uses`.

## Decisions where the spec leaves a choice

1. Six tasks, not five: the timeline playback logic (frame step, clock, beat step, music meters, beat-and-spectrum tracks) is Task 2, apart from the Show screen composition (Task 3), so it can be reviewed and rejected on its own.
2. Shared installation selection = `AppSettings.LastInstallationId` (already the cross-screen memory). No new selection service.
3. There is no stored show frame rate: "the timeline's Fps" is `TimelineViewModel.Fps` (the render rate). `ShowViewModel.Fps` sets it on both parts.
4. Selecting a scene starts nothing (nothing lights before Play). "The view loops it": while the scene plays, selecting another scene plays that one (today's `OnSelectedSceneChanged`). In scene mode ▶ plays the scene, ❚❚ and ■ stop it; |◀ and the frame steps are disabled.
5. Time `m:ss.ff` = minutes, seconds, hundredths, always with "." (a time code, not an entered number); frame number = `floor(Position / FrameSeconds + 1e-6)`.
6. Shift+arrow uses the music's beats whenever there are some (the snap switch is for the wheel) and does not pause; only the frame step pauses.
7. Key rows: time, value+unit, easing and the remove icon do not fit 330 px on one line. Line 1 = time, value, unit, remove icon; line 2 = easing.
8. Top bar Save/Open/New call `EffectTestViewModel`'s existing commands; both parts stop their output when another show becomes the open one (`ShowDocument.Changed`), so the top bar needs no stop logic of its own.
9. Bake bakes the open show (picked in the top bar); its own show combo goes.
10. The Music page's "Play with lights" becomes the Show transport. Its built-in beat-and-spectrum show becomes a "Add beat and spectrum tracks" button in the Music… flyout. Playing a song with no timeline is dropped (the guide says so).
11. Fill gaps stays on the Correct step only (it is the undoable one); the Scan step's Fill gaps and its command go.
12. The Scan screen shows today's `ScanView` (step 1) or `CorrectionView` (steps 2 and 3, sections by step): one view, so one point cloud, on screen at a time. Its narrow layout stays as it is; the collapse requirement is met on the Show screen.
13. The top bar lights state is the live output engine; scan patterns, Identify and the frame-rate test light LEDs without it (its "?" says so).
14. Property panel sections start open; their state is remembered per section name for the session.

## Long texts: where each goes

| Today (file:line) | Becomes | Task |
|---|---|---|
| CorrectionView.axaml:27 "Green: measured…" | `c:Help` beside the summary, colour names bold | 5 |
| CorrectionView.axaml:29 "On: the selected LED blinks…" | Help beside the on-lights switch | 5 |
| CorrectionView.axaml:41 "Drag it in the 3D view…" | Help beside heading "Selected LED" | 5 |
| CorrectionView.axaml:59 "Fill gaps lights every red LED…" | Help beside Fill gaps | 5 |
| CorrectionView.axaml:64 "Or by hand: find the camera…" | Help beside Find camera | 5 |
| CorrectionView.axaml:73 "Lights the LEDs the scan puts inside a slice…" | Help beside heading "Slice check" | 5 |
| CorrectionView.axaml:96 "Stand somewhere you did not scan from…" | Help beside heading "Automatic check" | 5 |
| ScanView.axaml:48 Fill gaps tooltip | gone with the button | 5 |
| EffectTestView.axaml:127 + TimelineView.axaml:144 library hints | one Help beside heading "Effects" | 3 |
| TimelineView.axaml:72 "Scenes are made on the Effects screen…" | Help beside "Scenes" (new text, scenes are here now) | 3 |
| TimelineView.axaml:85 "A group is a piece of timeline…" | Help beside "Groups" | 3 |
| TimelineView.axaml:137-138 lanes paragraph | Help at the end of the transport row, with the shortcuts | 3 |
| TimelineView.axaml:173 "Keyframe times… count from the clip's start" | Help beside heading "Clip" | 3 |
| TimelineView.axaml:183 "Loop starts over, Crop goes dark…" | Help beside the time-mode combo | 3 |
| MusicView.axaml calibration paragraph | Help beside "Latency calibration" | 3 |
| TimelineView.axaml:158 "Blend, priority… belong to the track" | section header "Track: <name>" + its Help | 4 |
| LayerEditorView.axaml:141 "Percent carries over…" | Help beside "Saved in" | 4 |
| LayerEditorView.axaml:154 + :157 expression hints | one Help beside the Base box | 4 |
| ParamEditorView.axaml:56 FormulaHint | Help (Text bound to `FormulaHint`) beside the formula box | 4 |
| LayerEditorView heading "Masks (the layer shows where all of them apply)" | "Masks" + Help | 4 |
| BakeView.axaml:10-11 "Stores a scene or a stretch…" | Help beside the title | 6 |
| BakeView.axaml:55-56 delete-all warning | stays visible, `Border.warning`, ≤ 120 chars | 6 |
| BakeView.axaml:68-69 "Every movie baked here is saved…" | Help beside the Backup title | 6 |
| BakeView.axaml:83-84 "Movies that are only on a device…" | Help beside "Copy movies from the devices" | 6 |
| BakeView.axaml:88-89 "A package (.lightshow)…" | Help beside "Packages" (Settings) | 6 |
| BakeView.axaml:97-98 checkbox sentences | "Include music files" / "Add the package's devices" + Help each | 6 |
| DevicesView.axaml:73-74 "Watch the lights…" | Help beside the test heading | 6 |
| DevicesView.axaml:75-76 flicker warning | stays visible, `Border.warning` | 6 |

---

### Task 1: Shared styles, help marker, top bar, shared installation selection

**Files:**
- Modify: `src/LightShow.App/App.axaml` (styles), `src/LightShow.App/ViewModels/ShellViewModel.cs`, `src/LightShow.App/Views/MainView.axaml` (top bar)
- Create: `src/LightShow.App/Controls/Help.cs`, `src/LightShow.App/ViewModels/IInstallationPage.cs`
- Modify: `src/LightShow.App/Pages/QuickScan.cs` (`InstallationChoice.Pick`)
- Modify (implement `IInstallationPage`, `Refresh` uses `Pick`): `Pages/ScanViewModel.cs:224`, `Pages/CorrectionViewModel.cs:427`, `Pages/EffectTestViewModel.cs:232`, `Pages/TimelineViewModel.cs:499`, `ViewModels/MusicViewModel.cs:141`, `Pages/BakeViewModel.cs:71`
- Modify: `Pages/EffectTestViewModel.cs:82` and `Pages/TimelineViewModel.cs:266` (`_document.Changed` stops the output first)
- Modify: `Pages/BakeViewModel.cs` (bakes the open show; `Shows`, `SelectedShow`, `OpenName` go)
- Modify views (installation combo, show block and local styles go): `Pages/ScanView.axaml:24-25`, `Pages/CorrectionView.axaml:7-17,24-25`, `Pages/EffectTestView.axaml:8-22,38-53` (keep its Undo/Redo buttons until Task 3), `Pages/TimelineView.axaml:8-18,35-47`, `Views/MusicView.axaml` (installation combo of "Lights"), `Pages/BakeView.axaml:14-21`, `Pages/LayerEditorView.axaml:68-82`
- Test: `src/LightShow.App.Tests/TopBarTests.cs` (new), `BakeTests.cs`, `ShowDocumentTests.cs`

**Interfaces:**
- Produces, styles in `App.axaml` (`<Application.Styles>` after `FluentTheme`): `TextBlock.title` (20, SemiBold, margin 0,0,0,8), `TextBlock.h` (15, SemiBold, margin 0,12,0,4), `TextBlock.hint` (Foreground `{DynamicResource SystemControlForegroundBaseMediumBrush}`, Wrap, MaxWidth 420, left aligned), `TextBlock.unit` (same brush, centred vertically, margin 4,0,0,0), `TextBlock.error` (OrangeRed, Wrap), `Border.warning` (Background `#33FFB000`, BorderBrush `#FFB000`, 1 px, radius 4, padding 8, MaxWidth 460, left) with `Border.warning TextBlock` wrapping, `TextBox.mono` and `TextBlock.mono` (FontFamily `Consolas,Menlo,monospace`), `ListBox.segmented` (horizontal StackPanel items panel, item padding 8,2, MinWidth 28), `Button.help` (18×18, radius 9, padding 0, font 11, margin 4,0), `Button.icon` (padding 4,0, MinWidth 24).
- Produces: `public sealed class Help : Button` (namespace `LightShow.App.Controls`) with `public static readonly StyledProperty<string?> TextProperty`; content "?", class `help`; on `Text` change sets `ToolTip.Tip` to a `TextBlock { MaxWidth = 320, TextWrapping = Wrap }` filled from `Parse(Text)`; `OnClick` toggles `ToolTip.SetIsOpen` (touch). `public static IReadOnlyList<Inline> Parse(string text)`: text split on `**`, odd parts bold `Run`s, `\n` → `LineBreak`.
- Produces: `public interface IInstallationPage { ObservableCollection<InstallationChoice> Installations { get; } InstallationChoice? Selected { get; set; } }` (the pages already have both members).
- Produces: `public static InstallationChoice? InstallationChoice.Pick(IEnumerable<InstallationChoice> choices, string? shared, string? current)` — the one with id `shared`, else id `current`, else the first, else null. Every `Refresh` above replaces its `keep` lookup with `Pick(Installations, _settings.LastInstallationId, Selected?.Id)`.
- Produces, `ShellViewModel`: ctor gains `AppSettings? settings = null` (DI resolves it); `public IInstallationPage? InstallationPage` (= `CurrentPage as IInstallationPage`, raised with `CurrentPage`); while a page is current the shell listens to its `PropertyChanged(Selected)` and writes `settings.LastInstallationId = page.Selected.Id` (a null selection writes nothing); `public EffectTestViewModel? ShowFile` (Task 1: `Pages.OfType<EffectTestViewModel>().FirstOrDefault()`); `public bool HasShowFile` (current page is `EffectTestViewModel`, `TimelineViewModel` or `BakeViewModel`); entering a page with the show file calls `ShowFile.RefreshShowNames()`; `public bool LightsOn => _output?.IsRunning == true` and `public string LightsText` ("Lights on" / "Lights off"), raised on `OutputEngine.StatusChanged`.
- Produces, `EffectTestViewModel.RefreshShowNames()` (public; the show-name half of `Refresh`).
- Produces, `BakeViewModel`: `public ShowDocument Document` (ctor `document ?? new ShowDocument(workspace)`); sources come from `Document.Show`; `Document.Changed += LoadSources`; the "unsaved changes" status stays.
- Top bar in `MainView.axaml` (`Border Name="TopBar"`, docked top above the notice): `ComboBox Name="InstallationPicker"` bound to `InstallationPage.Installations` / `InstallationPage.Selected`, visible when `InstallationPage` is not null; `StackPanel Name="ShowFile"` (visible `HasShowFile`): name `TextBox` → `ShowFile.ShowName`, saved shows `ComboBox` → `ShowFile.ShowNames`/`ShowFile.SelectedShowName`, buttons Open, Save, New → `ShowFile.LoadShowCommand`/`SaveShowCommand`/`NewShowCommand`; `TextBlock Name="LightsState"` → `LightsText` with `c:Help Text="On while a show, a preview or a check plays on the real lights. Scans and device tests light LEDs on their own."`.

- [ ] **Step 1: Write the failing tests** (`TopBarTests.cs`, workspace with installations "a" and "b"; shell via `App.CreateShell(ws, settings)`)

```csharp
[Fact] public void Pick_prefers_the_shared_selection_then_the_current_then_the_first()
{
    InstallationChoice a = new("a", "A"), b = new("b", "B");
    Assert.Equal(b, InstallationChoice.Pick([a, b], shared: "b", current: "a"));
    Assert.Equal(a, InstallationChoice.Pick([a, b], shared: "gone", current: "a"));
    Assert.Equal(a, InstallationChoice.Pick([a, b], shared: null, current: null));
    Assert.Null(InstallationChoice.Pick([], "a", "a"));
}

[AvaloniaFact] public void The_installation_picked_in_the_top_bar_is_the_one_every_screen_uses()
{
    shell.NavigateCommand.Execute("Scan");
    shell.InstallationPage!.Selected = shell.InstallationPage.Installations.Single(i => i.Id == "b");
    Assert.Equal("b", settings.LastInstallationId);
    shell.NavigateCommand.Execute("Bake");
    Assert.Equal("b", shell.InstallationPage!.Selected!.Id);
    ws.DeleteInstallation("b"); // as the Installations screen does: falls back to the first
    shell.NavigateCommand.Execute("Effects");
    Assert.Equal("a", shell.InstallationPage!.Selected!.Id);
    shell.NavigateCommand.Execute("Devices");
    Assert.Null(shell.InstallationPage);
}

[AvaloniaFact] public void Help_shows_bold_runs_in_its_tooltip_and_opens_on_press()
{
    var help = new Help { Text = "Drag **a clip** to move it." };
    var tip = Assert.IsType<TextBlock>(ToolTip.GetTip(help));
    Assert.Equal(320, tip.MaxWidth);
    var runs = tip.Inlines!.OfType<Run>().ToList();
    Assert.Equal(["Drag ", "a clip", " to move it."], runs.Select(r => r.Text));
    Assert.Equal(FontWeight.Bold, runs[1].FontWeight);
    // shown in a window: a click opens the tooltip
    window.MouseDown(center of help); window.MouseUp(...);
    Assert.True(ToolTip.GetIsOpen(help));
}
```

Further tests, same file:
- `Each_screen_shows_one_installation_picker_the_top_bars`: for Scan, Correct, Effects, Timeline, Music, Bake in a `MainView` window (1300×800): exactly one effectively visible `ComboBox` whose `ItemsSource` is `IEnumerable<InstallationChoice>`, and it is named `InstallationPicker`.
- `The_show_file_shows_on_the_show_screens_and_bake_only`: `HasShowFile` true on Effects, Timeline, Bake; false on Devices, Scan, Settings.
- `Hints_get_the_secondary_color_and_a_max_width`: a `TextBlock { Classes = { "hint" } }` in a window has `MaxWidth == 420` and a `Foreground` different from a plain `TextBlock`'s.
- `Views_keep_no_copies_of_the_shared_styles`: no `.axaml` under `src/LightShow.App` except `App.axaml` contains `Selector="TextBlock.h"`, `Selector="TextBlock.hint"` or `Selector="TextBlock.error"` (find the source folder from `[CallerFilePath]`).
- `The_lights_state_follows_the_live_output`: `new ShellViewModel([effects], new StartupInfo(), engine)` over a `VirtualDevice` installation (pattern of `QuickPathTests.Closing_the_window_while_playing_switches_the_lights_off`); after `effects.PlayCommand`: `LightsOn` true, `LightsText == "Lights on"`; after `StopCommand`: false, `"Lights off"`.
- In `ShowDocumentTests`: `Another_show_becoming_open_switches_off_what_played`: timeline output on (`PlayPauseCommand`), `_effects.ShowName = "Kept"`, save, `_effects.SelectedShowName = "Kept"`, `await _effects.LoadShowCommand.ExecuteAsync(null)` → `_timeline.IsOutputOn` false and the engine stops (`Until(() => !engine.IsRunning)`).
- In `BakeTests`: the `ViewModel(...)` helper opens "Xmas" in a `ShowDocument` and passes it; `The_open_show_is_baked_as_it_is_on_the_editing_screens_not_as_it_was_saved` loses `vm.Shows`/`vm.SelectedShow`: after `document.New(); document.Name = "Fresh"; document.Show.Scenes.Add(RedScene); vm.Entered();` assert `["Scene: Red"]` sources. New `Bake_follows_the_show_opened_in_the_top_bar`: `document.Open("Other")` (a saved show with one timeline "Song 2") → `vm.Sources` texts `["Timeline: Song 2"]` without calling `Entered`.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~TopBarTests|FullyQualifiedName~BakeTests|FullyQualifiedName~ShowDocumentTests"`. Expected: compile errors for `Help`, `Pick`, `InstallationPage`, `LightsOn`, `Document`.
- [ ] **Step 3: Implement** the interfaces above; remove the views' installation combos, the Effects/Timeline show blocks (lines named above), Bake's show combo and the four local style blocks (they now resolve from `App.axaml`; Effects' Undo/Redo buttons stay until Task 3). In `EffectTestViewModel` and `TimelineViewModel` replace `_document.Changed += SetShow` with a handler that first starts `Stop()` (not awaited: it turns `IsPlaying`/`IsOutputOn` off synchronously) and then calls `SetShow()`.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass (fix lookups of moved combos in existing view tests by using the top bar).
- [ ] **Step 5: Commit** `feat(app): shared styles, help marker, top bar with one installation and the show file`.

### Task 2: Timeline transport: frame step, clock, beat step, music meters, beat-and-spectrum tracks

**Files:**
- Modify: `src/LightShow.App/Pages/TimelineViewModel.cs` (`TimeText` 343, `PlayPause` 1371, `StepPlayhead` 1437, `Tick` 1477)
- Modify: `src/LightShow.App/ViewModels/MusicViewModel.cs` (`ShowToPlay` uses `TimelineViewModel.MusicTracks`)
- Test: `src/LightShow.App.Tests/TimelineTests.cs`

**Interfaces:**
- Produces on `TimelineViewModel`:
  - `public double FrameSeconds => 1 / Math.Clamp(Fps, 1, 60);`
  - `public int FrameNumber` and `public string FrameText` (`$"frame {FrameNumber}"`), raised with `Position` and `Fps`.
  - `public static string Clock(double seconds)` → `m:ss.ff` (rounded to hundredths, invariant "."); `TimeText => $"{Clock(Position)} / {Clock(Length)}"`.
  - `public void StepFrame(int frames)`: pause if playing, then `Seek(Position + frames * FrameSeconds)` (Seek clamps). Starts no output.
  - `public void StepBeat(int beats)`: from beat to beat of `Music.Beats` whenever there are beats (snap ignored), else `KeyStepSeconds` each; does not pause. `public const double KeyStepSeconds = 1;`. Implement by giving `StepPlayhead`'s body a private core `Step(double notches, bool byBeats, double seconds)`; `StepPlayhead(n)` = `Step(n, SnapToBeats, WheelStepSeconds)`.
  - `public static IReadOnlyList<Track> MusicTracks(double length)`: the two tracks of today's built-in show (`SpectrumByHeight` over `length`; `BeatPulse` with `floor` 0, `BlendMode.Add`), names "Spectrum" and "Beat".
  - `[RelayCommand(CanExecute = nameof(HasMusic))] AddMusicTracks()` adds `MusicTracks(Length)` to `Current` in one `Operation`; `public bool HasMusic => Music != null` (notify the command when `Analysis` changes).
  - `PlayPause`: when the output was off before this press and the music then fails to start, the output is stopped again (lights off) and `Status` says why.
  - `Tick()` first calls `_music?.Tick()` so the music meters follow the timeline's playback.

- [ ] **Step 1: Write the failing tests** (`TimelineTests`, `Fps = 4` → 0.25 s a frame)

```csharp
[Fact] public void The_clock_shows_minutes_seconds_and_hundredths()
{
    Assert.Equal("0:00.00", TimelineViewModel.Clock(0));
    Assert.Equal("1:01.50", TimelineViewModel.Clock(61.5));
    Assert.Equal("1:00.00", TimelineViewModel.Clock(59.999));
    Assert.Equal("10:00.00", TimelineViewModel.Clock(600));
}

[Fact] public async Task A_frame_step_pauses_moves_one_frame_and_the_lights_hold_it()
{
    _vm.Length = 10;
    await _vm.PlayPauseCommand.ExecuteAsync(null);
    _time.Advance(TimeSpan.FromSeconds(1)); _vm.Tick();
    _vm.StepFrame(1);
    Assert.False(_vm.IsPlaying);
    Assert.True(_vm.IsOutputOn);
    Assert.True(_engine.IsRunning);
    Assert.Equal(1.25, _vm.Position, 6);
    Assert.Equal(5, _vm.FrameNumber);
    Assert.Equal("0:01.25 / 0:10.00", _vm.TimeText);
    _time.Advance(TimeSpan.FromSeconds(1)); _vm.Tick();
    Assert.Equal(1.25, _vm.Position, 6); // held
    _vm.StepFrame(-1);
    Assert.Equal(1.0, _vm.Position, 6);
}

[Fact] public void Frame_steps_stop_at_the_ends_and_start_no_output()
{
    _vm.StepFrame(-1);
    Assert.Equal(0, _vm.Position);
    _vm.SeekCommand.Execute(_vm.Length - 0.1);
    _vm.StepFrame(1);
    Assert.Equal(_vm.Length, _vm.Position);
    Assert.False(_vm.IsOutputOn);
}
```

Further tests:
- `Shift_steps_go_from_beat_to_beat_or_by_a_second`: without music `StepBeat(1)` from 0 → 1, `StepBeat(-1)` → 0. With the test song loaded and `SnapToBeats = false`, from 0.3: `StepBeat(1)` → `beats.First(b => b > 0.3 + 1e-6)`; while playing `IsPlaying` stays true.
- `The_music_meters_follow_the_timelines_playback`: song loaded, playing, `_player.PositionSeconds = 2`, `_vm.Tick()` → `_vm.MusicPlayer!.Level == _vm.MusicPlayer.Analysis!.At(2).Level`.
- `Beat_and_spectrum_tracks_are_added_in_one_step`: without music `AddMusicTracksCommand.CanExecute(null)` false; with music: track count +2, clip contents `SpectrumByHeight` and `BeatPulse`, both `Duration == Length`, second track `Blend == BlendMode.Add`; one `UndoCommand` removes both.
- `When_the_music_cannot_start_the_lights_do_not_stay_on` (moves here from `MusicTests.Lights_do_not_stay_on_when_the_music_cannot_start`, which Task 3 deletes): song loaded, `_player.PlayFails = "No audio output."`, `PlayPauseCommand` → `IsPlaying` false, `IsOutputOn` false, engine stops, `Status == "No audio output."`.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~TimelineTests"`. Expected: compile errors (`Clock`, `StepFrame`, `FrameNumber`, `StepBeat`, `AddMusicTracksCommand`).
- [ ] **Step 3: Implement** the members above; `MusicViewModel.ShowToPlay` builds its timeline from `TimelineViewModel.MusicTracks(length)`.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `feat(app): frame step, m:ss.ff clock, beat step, music meters and beat-and-spectrum tracks on the timeline`.

### Task 3: Show screen (Effects + Timeline + Music merged)

**Files:**
- Create: `src/LightShow.App/Pages/ShowViewModel.cs`, `src/LightShow.App/Pages/ShowView.axaml`, `src/LightShow.App/Pages/ShowView.axaml.cs`
- Delete: `src/LightShow.App/Pages/EffectTestView.axaml(.cs)`, `src/LightShow.App/Pages/TimelineView.axaml(.cs)` (their content moves into `ShowView`)
- Modify: `Pages/EffectTestViewModel.cs`, `Pages/TimelineViewModel.cs` (`SyncShow()`; drop `IInstallationPage`)
- Modify: `ViewModels/MusicViewModel.cs` (no longer a page), `Views/MusicView.axaml` (flyout panel)
- Modify: `App.axaml.cs` (DI), `ViewModels/ShellViewModel.cs` (`ShowPage`, `ShowFile`, `HasShowFile`, undo), `Views/MainView.axaml` (templates, Undo/Redo in the top bar)
- Test: `src/LightShow.App.Tests/ShowTests.cs` (new); adapt `TimelineTests.cs` (lines 611-670, 677, 990, 1017, 1350), `EffectEditorTests.cs` (805-860), `QuickPathTests.cs` (45-65), `MusicTests.cs`, `ViewModelTests.cs`, `ShellViewTests.cs`

**Interfaces:**
- Consumes: Task 1 `IInstallationPage`, `Help`, styles, `ShowFile`; Task 2 `StepFrame`, `StepBeat`, `Clock`, `FrameText`, `AddMusicTracksCommand`.
- Produces on `EffectTestViewModel` and `TimelineViewModel`: `public void SyncShow()` = the "read again what the other screen changed" block of today's `Entered` (`EffectTestViewModel.cs:251-257`, `TimelineViewModel.cs:518-525`); `EffectTestViewModel.SyncShow` also calls `RefreshShowNames()`. `Entered()` = `Refresh(); SyncShow();` (+ timer and music for the timeline as today).
- Produces `MusicViewModel : ObservableObject` (was `PageViewModel`). Removed: `Installations`, `Selected`, `Shows`, `SelectedShow`, `Timelines`, `SelectedTimeline`, `HasTimelineChoice`, `BuiltInShow`, `Refresh`, `Entered`, `LeaveAsync`, the timer, `OpenCommand`, `WithLights`, `PlayWithLightsCommand`, `StopLightsCommand`, `ShowToPlay`. `ToggleCalibration(string? installationId)` (command parameter = installation id; null → "Pick an installation first (create one on the Installations screen)."). Kept: `Volume`, `LoadAsync`, `CancelCommand`, `FilePath`, `Analysis`, `IsBusy`, `Progress`, `Status`, `PlayPauseCommand`, `SeekCommand`, meters, `Tick`, `Calibration`.
- Produces:

```csharp
public enum ShowMode { Timeline, Scene }

public sealed partial class ShowViewModel : PageViewModel, IInstallationPage
{
    public ShowViewModel(EffectTestViewModel effects, TimelineViewModel timeline, MusicViewModel? music = null); // base("Show"), starts in Timeline mode
    public EffectTestViewModel Effects { get; }
    public TimelineViewModel Timeline { get; }
    public MusicViewModel? Music { get; }
    public ShowMode Mode { get; }                 // observable; IsSceneMode, IsTimelineMode
    public bool IsSwitching { get; }              // observable; the view is disabled meanwhile
    public SceneViewModel? EditedScene { get; set; } // null in Timeline mode; set: Effects.SelectedScene = value, switch to Scene
    public IAsyncRelayCommand EnterTimelineCommand { get; }
    public EffectLibraryViewModel Library { get; } // the active part's
    // the view: the active part's
    public IReadOnlyList<Vector3>? Positions { get; } public IReadOnlyList<Rgb>? Colors { get; }
    public IReadOnlyList<ViewHandle>? Handles { get; } public bool IsFlat { get; } public CoordinateUnit DisplayUnit { get; }
    public IRelayCommand<HandleDrag> MoveHandleCommand { get; }
    // where to play: setters write both parts, getters read Timeline
    public bool OnLights { get; set; } public bool In3D { get; set; } public double Fps { get; set; }
    // transport
    public bool IsPlaying { get; }                // Timeline.IsPlaying or Effects.IsPlaying by mode
    public string PlayGlyph { get; }              // "▶" or "❚❚"
    public IAsyncRelayCommand PlayPauseCommand { get; } // Timeline: Timeline.PlayPause; Scene: Effects.Play or Effects.Stop
    public IAsyncRelayCommand StopCommand { get; }      // Effects.Stop and Timeline.Stop
    public IRelayCommand GoToStartCommand { get; }      // Timeline.Seek(0); CanExecute IsTimelineMode
    public IRelayCommand StepBackCommand { get; }       // Timeline.StepFrame(-1); CanExecute IsTimelineMode
    public IRelayCommand StepForwardCommand { get; }    // Timeline.StepFrame(1); CanExecute IsTimelineMode
    public IAsyncRelayCommand PlaceSceneCommand { get; } // to Timeline mode, Timeline.SelectedScene = Effects.SelectedScene.Scene, Timeline.PlaceScene
    public IRelayCommand UndoCommand { get; } public IRelayCommand RedoCommand { get; } // active part's, then other.SyncShow()
    public bool CanUndo { get; } public bool CanRedo { get; }
    public IAsyncRelayCommand ToggleCalibrationCommand { get; } // stops both parts, then Music.ToggleCalibration(Selected?.Id)
    public string Status { get; }                 // whichever part set its Status last
    public string? Notice { get; }                // likewise
    public bool LeftOpen { get; set; } public bool RightOpen { get; set; } // narrow window panels
    // IInstallationPage: the active part's Installations / Selected
}
```

  Switching parts (the order matters, like `ShellViewModel.SwitchAsync`):

```csharp
private async Task SwitchTo(ShowMode mode)
{
    if (Mode == mode) return;
    PageViewModel left = mode == ShowMode.Scene ? Timeline : Effects, entered = mode == ShowMode.Scene ? Effects : Timeline;
    Mode = mode;                       // the view changes at once
    if (!_isCurrent) return;           // Entered() enters the active part later
    IsSwitching = true;
    try { await left.LeaveAsync(); } catch (Exception) { /* as the shell: go on */ }
    finally { IsSwitching = false; }
    if (Mode == mode) entered.Entered();   // a later switch wins
}
```

  `Entered()`: `_isCurrent = true`; active part `Entered()`, other part `SyncShow()`. `LeaveAsync()`: `_isCurrent = false`; `Task.WhenAll(Effects.LeaveAsync(), Timeline.LeaveAsync(), Music?.Calibration.StopAsync())`.
- Shell: `public ShowViewModel? ShowPage`; `ShowFile => ShowPage?.Effects`; `HasShowFile` = current page is `ShowViewModel` or `BakeViewModel`; top bar `StackPanel Name="UndoBar"` (visible when current page is `ShowViewModel`) with Undo/Redo bound to `ShowPage.UndoCommand`/`RedoCommand`, enabled by `ShowPage.CanUndo`/`CanRedo`, tooltips "Undo (Ctrl+Z), up to 50 steps" / "Redo (Ctrl+Y)".
- DI (`App.axaml.cs`): `EffectTestViewModel` and `TimelineViewModel` become concrete singletons (same arguments as today); `.AddSingleton<PageViewModel>(s => new ShowViewModel(effects, timeline, music))` in place of the Effects, Timeline and Music page registrations. Pages: Devices, Installations, Scan, Correct, Show, Bake, Settings.
- `ShowView.axaml` layout (names are used by tests):
  - Outer `DockPanel`: `Notice` (`TextBlock.error`) top, `Status` (SemiBold) bottom; `IsEnabled="{Binding !IsSwitching}"`; KeyBindings Ctrl+Z/Ctrl+Y → `UndoCommand`/`RedoCommand`.
  - `Grid ColumnDefinitions="280,*,360"`.
  - `Border Name="LeftPanel"` (col 0): heading "Effects" + Help ("**Click**: play it on the lights while the list has the focus. **Double-click**: add it (a layer of the scene, or a clip at the playhead). **Drag** onto a track: a clip there."); `ContentControl Content="{Binding Library}"` → `EffectLibraryView AllowDrag="True"`; "Add as layer" (`Effects.AddLayerCommand`, visible `IsSceneMode`). "Scenes" + Help ("A scene is a stack of layers. **Select** one to edit it here. **Place at playhead** copies its layers onto new tracks."): `ListBox Effects.Scenes`, `SelectedItem="{Binding EditedScene}"`, name box (`Effects.SelectedScene.Name`), Add scene, Remove, Place at playhead. `StackPanel Name="GroupsArea"`: "Groups" + Help (today's text), `Timeline.Groups` list, name, Group the selected clips, Place copy, Edit group.
  - Centre (col 1) `Grid RowDefinitions="*,Auto,Auto,Auto,Auto,Auto"`: row 0 `PointCloudView` bound to the forwarded view properties; row 1 banners: group editing (today's) and scene editing ("Editing scene '<name>'" + "Back to the timeline" → `EnterTimelineCommand`, visible `IsSceneMode`); row 2 `WrapPanel Name="TimelineBar"`: timeline combo + Add, Length box + `s` unit, Add clip, Remove clips, Add track, Remove track; row 3 `DockPanel Name="MusicStrip"`: `Timeline.MusicName`, `WaveformView` (height 32; `Timeline.Music` peaks/beats/duration, `Timeline.Position`, `Timeline.SeekCommand`), "Music…" button with `Flyout`: "Choose music…" (`Timeline.OpenMusicCommand`), "No music", "Add beat and spectrum tracks", `views:MusicView DataContext="{Binding Music}"`, calibration Start/Stop (`ToggleCalibrationCommand`, content `Music.Calibration.StartText`); row 4 `WrapPanel Name="Transport"`: `|◀` `◀|` `PlayGlyph` (accent) `|▶` `■` (tooltips "To the start", "One frame back (Left)", "Play or pause (Space)", "One frame forward (Right)", "Stop: lights off"), `Timeline.TimeText`, `Timeline.FrameText`, Snap to beats, Loop selection + `LoopText`, Real lights (`OnLights`), 3D (`In3D`), fps box (`Fps`, NumberText.Three, LostFocus), lanes Help (below), narrow-only toggles "Effects" (`LeftOpen`) and "Properties" (`RightOpen`); row 5 `ScrollViewer Name="LanesHost"` (MaxHeight 300, MinHeight 120) → `TimelineLanes Timeline="{Binding Timeline}"`.
  - `Border Name="RightPanel"` (col 2), `ScrollViewer`: Scene mode: "Layers (bottom first)" + Help, `Effects.Layers` list, Up/Down/Remove, Preview / Stop preview, Loop + seconds box, "Preview a group" + group combo, then `Effects.SelectedLayer` → `LayerEditorView`. Timeline mode: today's `TimelineView.axaml:153-242` (track, "Clip" with Start/Length/Fade in/Fade out boxes each with unit `s` and the Help from the table, group copy with time-mode Help, adjustable on copies, `Timeline.Editor` → `LayerEditorView`).
  - Lanes Help text (exact): `**Top band**: move the playhead. **Drag a clip** to move it, its edges to resize; **Ctrl+click** selects several. **Wheel** scrolls, **Ctrl+wheel** zooms, the **tilt wheel** moves the playhead. **Drag an effect** from the list onto a track to make a clip. **Right-drag** draws a stretch to loop; right-click or **Esc** clears it.\n**Space** play or pause · **Left/Right** one frame · **Shift+Left/Right** one beat (1 s without beats) · **Ctrl+Z/Ctrl+Y** undo, redo.`
  - Narrow (`ContainerQuery Name="ShowArea" Query="max-width:900"` on the root): `LeftPanel`/`RightPanel` hidden; with class `open` (bound `Classes.open="{Binding LeftOpen}"`/`RightOpen`) shown over the centre (`Grid.Column` 1, `ZIndex` 1); the two toggles visible only there.
- `ShowView.axaml.cs`: tunnel `KeyDown` handler; acts only when the focused element is not a `TextBox` and has `Transport` or `LanesHost` among its visual ancestors (Esc: anywhere in the view but a `TextBox`): Space → `PlayPauseCommand`, Left/Right → `StepBackCommand`/`StepForwardCommand`, Shift+Left/Right → `Timeline.StepBeat(∓1/±1)` (Timeline mode), Esc → `Timeline.ClearLoopRangeCommand`; handled. Tunnel `PointerPressed` on `LanesHost`, `TimelineBar` and `GroupsArea` runs `EnterTimelineCommand`.
- `MusicView.axaml` becomes the flyout panel: progress + Cancel, `Status`, `MusicVolumeView`, the five meters, "Latency calibration" + Help (table), audio output, hint, offset slider + box + `ms`, "Save for this output", calibration status. Title, Open, waveform, play row and "Lights" section go.

- [ ] **Step 1: Write the failing tests** (`ShowTests.cs`; VM tests build `EffectTestViewModel`/`TimelineViewModel` over one `ShowDocument` and one `OutputEngine` on a `VirtualDevice`, like `ShowDocumentTests`)

```csharp
[Fact] public async Task Switching_parts_switches_off_what_the_other_part_lit()
{
    var show = Show(); show.Entered();
    show.EditedScene = show.Effects.Scenes[0];
    Assert.Equal(ShowMode.Scene, show.Mode);
    Assert.Same(show.Effects.Library, show.Library);
    await show.PlayPauseCommand.ExecuteAsync(null);   // plays the scene
    Assert.True(show.Effects.IsPlaying && engine.IsRunning);
    await show.EnterTimelineCommand.ExecuteAsync(null);
    Assert.False(show.Effects.IsPlaying);
    Assert.False(engine.IsRunning);
    Assert.True(device.IsOff);
    Assert.Equal(ShowMode.Timeline, show.Mode);
    Assert.Same(show.Timeline.Library, show.Library);
    Assert.Null(show.EditedScene);
}

[Fact] public void Undo_in_one_part_refreshes_the_other()
{
    show.EditedScene = show.Effects.Scenes[0];
    show.Effects.SelectedScene!.Name = "Glow";
    show.EnterTimelineCommand.Execute(null);
    show.UndoCommand.Execute(null);
    Assert.Equal("Scene 1", show.Effects.Scenes[0].Name);
    Assert.Contains(show.Effects.Scenes[0].Scene, document.Show.Scenes); // not a stale object
}
```

Further tests:
- `The_view_shows_the_active_parts_lights_and_handles`: Timeline mode → `show.Positions` same as `Timeline.Positions`; scene mode with a sphere layer → `show.Handles` equals `Effects.Handles`; `MoveHandleCommand` moves the sphere's x (as `EffectEditorTests` handle tests).
- `The_transport_follows_the_part`: Timeline mode `StepForwardCommand.CanExecute(null)` true and moves `Timeline.Position` by `Timeline.FrameSeconds`; scene mode `GoToStart`/`StepBack`/`StepForward` `CanExecute` false; `PlayGlyph` "▶" → "❚❚" while the scene plays; `StopCommand` → lights off.
- `Place_at_playhead_puts_the_edited_scene_on_the_timeline`: scene "Glow" with two layers, `PlaceSceneCommand` → Timeline mode, `Timeline.Clips.Count == 2` at `Timeline.Position`.
- `Where_to_play_is_set_for_both_parts`: `show.OnLights = false; show.Fps = 20` → both parts' `OnLights` false and `Fps == 20`.
- `Leaving_the_page_stops_both_parts_and_the_calibration`: timeline playing → `await show.LeaveAsync()` → engine stopped, `Timeline.IsOutputOn` false; calibration running → stopped.
- `Calibration_from_the_music_flyout_stops_playback_first`: timeline playing → `ToggleCalibrationCommand` → `Timeline.IsOutputOn` false, `Music.Calibration.IsRunning` true.
- `The_status_line_shows_what_was_said_last`: `Effects.SaveShowCommand` → `show.Status` starts with "Saved"; a timeline action after it → the timeline's text.
- `The_show_screen_renders_with_the_transport_right_above_the_lanes` (MainView 1400×800, "Show"): one `PointCloudView`, one `TimelineLanes`, one `EffectLibraryView`; `Grid.GetRow(LanesHost) == Grid.GetRow(Transport) + 1`; Transport holds buttons "|◀", "◀|", "▶", "|▶", "■".
- `Show_keys_move_the_playhead_only_outside_text_boxes`: focus the lanes, `window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None)` → `Timeline.Position == Timeline.FrameSeconds`; Shift+ArrowRight → +1 s; focus the effect search box, ArrowRight and Space → `Position` unchanged and `IsPlaying` false; Esc in the lanes clears `LoopRange` (move the Esc part of `TimelineTests` line 1015-1024 here).
- `A_narrow_window_keeps_the_panels_behind_buttons`: `ShowView` at width 600 → `LeftPanel`/`RightPanel` not effectively visible; `LeftOpen = true` → `LeftPanel` visible.
- `The_music_strip_waveform_seeks_the_timeline` (replaces `MusicTests.The_view_shows_the_waveform_and_a_click_on_it_seeks`): song loaded on the timeline, strip `WaveformView.Peaks` same as `Timeline.Music.WaveformPeaks`, `SeekCommand.Execute(4.0)` → `Timeline.Position == 4`.
- `The_top_bar_has_undo_on_the_show_page_only`: `UndoBar` visible on Show, hidden on Bake; after a layer add on the Show page `UndoBar`'s Undo is enabled.
- In `MusicTests`: `A_device_change_mid_show_switches_to_that_devices_offset` and `A_show_with_several_timelines_plays_the_one_that_is_picked` play through a `TimelineViewModel` built over the same fakes (song as the timeline's music; second test selects timeline "Finale" and asserts blue frames) instead of `PlayWithLights`; `Lights_do_not_stay_on_when_the_music_cannot_start` is deleted (Task 2's `When_the_music_cannot_start_the_lights_do_not_stay_on` covers it); calibration tests pass the installation id to `ToggleCalibrationCommand`; `The_volume_slider_shows_on_the_music_screen_and_moves_the_volume` stays (MusicView is the flyout panel), renamed `…_on_the_music_panel…`.
- Adapted: `TimelineTests.The_Effects_and_Timeline_screens_edit_one_show_without_saving_in_between` uses `show = shell.Pages.OfType<ShowViewModel>().Single()`; `Navigate("Effects")` → `Navigate("Show"); show.EditedScene = effects.SelectedScene`; `Navigate("Timeline")` → `await show.EnterTimelineCommand.ExecuteAsync(null)`; other `Navigate("Timeline")` → `Navigate("Show")`; `OfType<TimelineView>()` → `OfType<ShowView>()`; `OfType<EffectLibraryView>().Single()` stays single. `EffectEditorTests` 805-860 and `QuickPathTests` 45-65: `Navigate("Show")`, `show.EditedScene = …`, `OfType<ShowView>()`, and count only `IsEffectivelyVisible` editors. `ViewModelTests` list: `["Devices", "Installations", "Scan", "Correct", "Show", "Bake", "Settings"]`; `ShellViewTests` item count 7, Settings at index 6. Task 1's `TopBarTests` navigate "Show" where they named "Effects", "Timeline" or "Music" (the Music page has no picker any more: drop it from the screen list).

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~ShowTests"`. Expected: compile errors (`ShowViewModel`, `ShowView`).
- [ ] **Step 3: Implement** `ShowViewModel`, `ShowView`, `SyncShow`, the `MusicViewModel` cut, DI, shell and top bar; delete `EffectTestView` and `TimelineView`; `MainView` templates: `ShowViewModel` → `ShowView`, the Effects/Timeline/Music templates go.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `feat(app): one Show screen with effects, scenes, groups, music strip and transport beside the lanes`.

### Task 4: Property panel: sections, segmented mode, unit beside value, key strip, track label

**Files:**
- Modify: `src/LightShow.App/Pages/EffectEditorParts.cs` (`EditorContext`, `ParamViewModel`, `LayerViewModel.BuildParams` 886)
- Modify: `src/LightShow.App/Pages/LayerEditorView.axaml`, `src/LightShow.App/Pages/ParamEditorView.axaml`
- Create: `src/LightShow.App/Controls/KeyStrip.cs`, `src/LightShow.App/Controls/SectionMemory.cs`, `src/LightShow.App/Pages/ParamHelp.cs`
- Modify: `Pages/TimelineViewModel.cs` (`BuildEditorCore` sets `TrackName`, `ClipSeconds`), `Pages/EffectTestViewModel.cs` (`ClipSeconds = PreviewSeconds`)
- Test: `src/LightShow.App.Tests/EffectEditorTests.cs`, `TimelineTests.cs`, `UndoAndPreviewTests.cs` (lookups only)

**Interfaces:**
- Produces on `EditorContext`: `public string? TrackName { get; set; }` (null on the Effects side), `public double ClipSeconds { get; set; } = 4`.
- Produces on `LayerViewModel`: `public string LayerHeader` ("Layer", or `$"Track: {TrackName}"`); `public string LayerHelp` ("How this layer mixes with the layers below it." / "Blend, priority, opacity, white light and masks belong to the track: they apply to all its clips."); `public IReadOnlyList<ParamViewModel> ShapeParams` and `PositionParams` (built in `BuildParams` from `Params`: position = the params whose `dim` is X, Y or Z; balls keep theirs in their ball); `public bool HasPosition`. `Params` keeps all of them (handles and tests use it).
- Produces on `ParamViewModel`: `public string? Help` (`ParamHelp.For(Label)`), `public double Span { get; init; }` (from `ctx.ClipSeconds`), `[ObservableProperty] KeyframeViewModel? SelectedKey`, `public static FuncValueConverter<ParamKind, string> KindGlyph` ("=", "◆", "♫", "f(x)") and `KindName` ("Fixed", "Keys", "Music", "Formula").
- Produces: `public static class ParamHelp { public static string? For(string label); }` — one sentence per parameter label of every registered effect (what it does, its unit or range), e.g. `softness` → "How gradually the edge fades: 0 is a hard edge.".
- Produces: `public sealed class KeyStrip : Control` with `Keys` (`IList<KeyframeViewModel>?`), `Span` (double), `SelectedKey` (two-way); draws a diamond per key at `x = time / max(Span, last key time, 1) * width`; press selects the key under the pointer. `public static int KeyAt(IReadOnlyList<double> times, double span, double width, double x, double tolerance = 6)` → index of the nearest key within `tolerance` pixels, else -1.
- Produces: `public static class SectionMemory` with attached `string? Key` on `Expander`: on attach `IsExpanded = remembered ?? true`; `IsExpanded` changes are remembered (static dictionary, session only); `public static void Forget()` (tests).
- `LayerEditorView.axaml`: title (effect name, `TextBlock.title`), then `Expander`s with `SectionMemory.Key`: "Layer" (header `LayerHeader` + Help `LayerHelp`; blend, priority, opacity, white light), "Color" (`HasColor` or palettes; swatch + hex + R/G/B, palette with preview), "Effect" (saved in + Help from the table, shell, axis, `ShapeParams`), one per ball (header "Ball k", Remove ball, colour, its params), "Position" (`HasPosition`; `PositionParams`; Help "Drag the handle in the view to move it."), "Expression" (`IsExpression`; mode, Base box `mono` + Help from the table, channels `mono`, errors), "Masks" (+ Help "The layer shows only where all its masks apply."; masks, Add mask). Mask number fields keep label · box · `TextBlock.unit`.
- `ParamEditorView.axaml`: line 1 `DockPanel`: `ListBox Name="Mode" Classes="segmented"` (items `Kinds`, `SelectedItem="{Binding Kind}"`, item text `KindGlyph`, tooltip `KindName`) docked right; for `IsConstant` the value box (width 80) and `TextBlock.unit` docked right; label + `c:Help Text="{Binding Help}"` (hidden when null) fill. Line 2 (constant): slider. Keys: `KeyStrip` (height 16) then a `ListBox` of keys (`SelectedItem="{Binding SelectedKey}"`), each row two lines: line 1 "at" time box (64) `s`, value box (80) + unit, remove `Button.icon` "✕" (tooltip "Remove key") right; line 2 easing combo (width 140, today's labels and tooltip); "Add key". Music: input combo, then "Silent" box + unit, "Full" box + unit. Formula: `TextBox.mono` + Help (`FormulaHint`) + error.

- [ ] **Step 1: Write the failing tests** (`EffectEditorTests`)

```csharp
[Fact] public void The_key_strip_finds_the_key_under_the_pointer()
{
    double[] times = [0, 1, 3];
    Assert.Equal(1, KeyStrip.KeyAt(times, span: 4, width: 400, x: 102));
    Assert.Equal(2, KeyStrip.KeyAt(times, 4, 400, 300));
    Assert.Equal(-1, KeyStrip.KeyAt(times, 4, 400, 200));
    Assert.Equal(0, KeyStrip.KeyAt(times, 0, 400, 3));   // span 0 → the last key or 1 s
}

[Fact] public void Every_effect_parameter_has_a_help_text()
{
    foreach (var info in EffectRegistry.All)
        foreach (string key in info.Create().Params.Keys)
            Assert.False(string.IsNullOrWhiteSpace(ParamHelp.For(BallViewModel.ParamLabel(key))), $"{info.TypeName}: {key}");
}
```

Further tests:
- `Position_parameters_are_listed_apart`: Sphere layer → `PositionParams` labels `["x", "y", "z"]`, `ShapeParams` has none of them, `Params` has all; Solid → `HasPosition` false.
- `The_layer_editor_shows_its_fields_in_sections` (headless `LayerEditorView`, Balls with 2 balls): `Expander` headers include "Layer", "Effect", "Ball 1", "Ball 2", "Masks"; Sphere: "Position" present.
- `A_closed_section_stays_closed_for_the_session`: collapse "Masks" in one view, a new `LayerEditorView` has "Masks" collapsed; `finally SectionMemory.Forget()`.
- `A_parameter_row_has_the_mode_beside_the_value_and_the_unit_beside_it` (`ParamEditorView` in a 360 px window, Sphere `x` in meters): `ListBox "Mode"` with 4 items; selecting index 1 → `Kind == ParamKind.Keyframes`; a `TextBlock` with class `unit` and text "m" is right of the value box (`Bounds.X` larger).
- `Key_rows_fit_a_360_pixel_panel`: keyframes with 2 keys in a `ParamEditorView` 330 wide → no descendant's right edge (relative to the view) beyond 330; clicking the second diamond of the `KeyStrip` selects `Keys[1]` in `SelectedKey`.
- `TimelineTests.Track_settings_say_they_belong_to_the_track`: a clip on a track named "Base" → `_vm.Editor!.LayerHeader == "Track: Base"`; on the Effects side a layer's `LayerHeader == "Layer"`.
- Existing de-DE tests of the number boxes (`UndoAndPreviewTests` ~383, `EffectEditorTests` ~460) keep passing with only control lookups adapted.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~EffectEditorTests|FullyQualifiedName~TimelineTests"`. Expected: compile errors (`KeyStrip`, `ParamHelp`, `PositionParams`, `LayerHeader`).
- [ ] **Step 3: Implement** the members, controls and the two views above.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `feat(app): property panel in sections with mode switch, units beside values, key strip and track label`.

### Task 5: Scan screen with Scan · Correct · Check

**Files:**
- Create: `src/LightShow.App/Pages/ScanPageViewModel.cs`, `src/LightShow.App/Pages/ScanPageView.axaml(.cs)`
- Modify: `Pages/ScanViewModel.cs` (Fill gaps goes: command 559-565, `FillGapsAsync`, the `FillGaps` lines in `Cancel`/`LeaveAsync`, `GapFill` if unused), `Pages/ScanView.axaml` (title, Fill gaps button; flashing warning)
- Modify: `Pages/CorrectionViewModel.cs` (`IsCheckStep`), `Pages/CorrectionView.axaml` (title; sections by step; help from the table)
- Modify: `App.axaml.cs` (Scan and Correction concrete singletons, `ScanPageViewModel` page, Installations "Scan" opens step 1), `Views/MainView.axaml` (template)
- Test: `src/LightShow.App.Tests/ScanPageTests.cs` (new); adapt `GapFillTests.cs`, `QuickPathTests.cs`, `ViewModelTests.cs`, `ShellViewTests.cs`, `InstallationsViewModelTests.cs`

**Interfaces:**
- Consumes: Task 1 `IInstallationPage`, `Help`, styles.
- Produces:

```csharp
public enum ScanStep { Scan, Correct, Check }

public sealed partial class ScanPageViewModel : PageViewModel, IInstallationPage
{
    public ScanPageViewModel(ScanViewModel scan, CorrectionViewModel correction); // base("Scan")
    public ScanViewModel Scan { get; }
    public CorrectionViewModel Correction { get; }
    public ScanStep Step { get; set; }        // observable
    public IReadOnlyList<ScanStep> Steps { get; }
    public static FuncValueConverter<ScanStep, string> StepLabel { get; } // "1 Scan", "2 Correct", "3 Check"
    public bool IsSwitching { get; }
    // IInstallationPage: Scan's in step Scan, else Correction's
}
```

  Step change while the page is current: Scan ↔ Correct/Check leaves the old view model and enters the new one exactly as `ShowViewModel.SwitchTo` does; Correct ↔ Check only sets `Correction.IsCheckStep`. While not current the step is only recorded. `Entered()` enters the step's view model; `LeaveAsync()` = `Task.WhenAll(Scan.LeaveAsync(), Correction.LeaveAsync())`.
- Produces on `CorrectionViewModel`: `[ObservableProperty] public partial bool IsCheckStep { get; set; }`; set to false: `Slice.IsOn = false` and `Verification.CaptureCancelCommand.Execute(null)`.
- `ScanPageView.axaml`: `ListBox Classes="segmented"` of `Steps` (`StepLabel`) bound to `Step`, `IsEnabled="{Binding !IsSwitching}"`; below it `ScanView` (DataContext `Scan`, visible in step Scan) or `CorrectionView` (DataContext `Correction`, visible otherwise). `ScanView` gets `Border.warning` "Capturing flashes the lights in fast patterns." above Capture stop (if no such warning is visible today); units beside boxes ("Tree height" · box · `m`, "Wall width" · box · `m`, "Hold per pattern" · box · `ms`). `CorrectionView`: top (both steps) summary + legend Help, on-lights switch + Help, Save, Undo; Correct (`!IsCheckStep`): LEDs, Selected LED (+ Help) with nudge, interpolate, mark correct, "LEDs the scan did not see" with Fill gaps (+ Help), Find camera (+ Help), freeze, place by depth; Check (`IsCheckStep`): Slice check (+ Help), Automatic check (+ Help), and the Selected LED section again so a misplaced LED is fixed where it was found.
- DI: Installations' "Scan" callback sets `ScanPageViewModel.Step = ScanStep.Scan`, then navigates "Scan". Pages: Devices, Installations, Scan, Show, Bake, Settings.

- [ ] **Step 1: Write the failing tests** (`ScanPageTests`, Scan and Correction over a workspace with a scanned installation "a", demo mode / fakes as in `ScanWizardTests` and `CorrectionTests`)

```csharp
[Fact] public async Task The_steps_share_one_installation_and_correct_shows_the_saved_scan()
{
    var page = Page(); page.Entered();
    settings.LastInstallationId = "a";      // as the top bar writes it
    page.Step = ScanStep.Correct;
    await Until(() => !page.IsSwitching);
    Assert.Equal("a", page.Correction.Selected!.Id);
    Assert.Same(page.Correction.Installations, page.Installations);
    Assert.Equal(ws.LoadInstallation("a").Leds.Count, page.Correction.Positions!.Count);
}
```

Further tests:
- `Going_to_scan_ends_the_correction_lights_and_leaving_check_ends_the_slice`: Correct step with `OnLights` true and an LED selected (blinking on the fake device) → `Step = Scan` → device off, `Correction.OnLights` false; Check step with `Slice.IsOn` → `Step = Correct` → `Slice.IsOn` false.
- `A_capture_is_cancelled_when_the_step_changes`: Scan step with a capture running (`ScanWizardTests` slow-capture pattern) → `Step = Correct` → `Scan.IsBusy` false and the lights off.
- `Fill_gaps_is_offered_once` (`ScanPageView` in a window): visible buttons with content "Fill gaps": 0 in step Scan, 1 in step Correct.
- `One_point_cloud_shows_at_a_time`: in each step exactly one effectively visible `PointCloudView`.
- `The_installations_scan_button_opens_the_scan_step`: shell, page left on step Correct, Installations' `OpenScanCommand` → current page "Scan", `Step == ScanStep.Scan`.
- `GapFillTests.Scan_screen_fills_the_gaps_of_the_saved_scan_and_saves_it` is deleted with the Scan step's Fill gaps; `Correct_screen_fills_the_gaps_as_one_step_that_undo_takes_back` covers filling gaps. Other `ScanView`/`CorrectionView` tests: only lookups of the removed title/combo change. `QuickPathTests` "Scan" still finds one `ScanView`. `ViewModelTests` list `["Devices", "Installations", "Scan", "Show", "Bake", "Settings"]`; `ShellViewTests` count 6, Settings at index 5. `TopBarTests.Each_screen_shows_one_installation_picker_the_top_bars` checks step Scan and step Correct of the Scan page instead of the Correct page.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~ScanPageTests"`. Expected: compile errors (`ScanPageViewModel`, `ScanStep`).
- [ ] **Step 3: Implement** the page, the view, `IsCheckStep`, the Fill gaps removal on Scan, DI.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `feat(app): Scan screen with Scan, Correct and Check steps on one page`.

### Task 6: Navigation groups, Output (Bake, Backup), packages in Settings, help everywhere, user guide

**Files:**
- Modify: `src/LightShow.App/ViewModels/PageViewModel.cs` (`Group`, `GroupHeader`), `ViewModels/ShellViewModel.cs` (headers), `Views/MainView.axaml` (nav item template; Settings template goes)
- Create: `src/LightShow.App/Views/SettingsView.axaml(.cs)`, `src/LightShow.App/Pages/BackupView.axaml(.cs)`
- Modify: `ViewModels/SettingsViewModel.cs` (packages), `Pages/BakeViewModel.cs` (`BackupPageViewModel` added in this file; `Packages` goes), `Pages/BakeView.axaml` (backup and packages go; help, warning, units), `Views/DevicesView.axaml:73-76`, `Views/InstallationsView` part of `MainView.axaml` (styles only), `App.axaml.cs`
- Modify: `docs/USER-GUIDE.md`, `docs/QUICKSTART.md`
- Test: `ViewModelTests.cs`, `ShellViewTests.cs`, `BakeTests.cs`, `src/LightShow.App.Tests/TextTests.cs` (new)

**Interfaces:**
- Produces: `PageViewModel(string title, string? group = null)`; `public string Group` (`group ?? title`); `public string? GroupHeader { get; internal set; }` — set by the shell to `Group` on the first page of each group whose `Group != Title`. Groups: Devices, Installations → "Setup"; Bake, Backup → "Output".
- Produces: `public sealed class BackupPageViewModel(BakeViewModel bake) : PageViewModel("Backup", "Output"), IInstallationPage` — `Bake`, forwards `Installations`/`Selected` (re-raises the bake's `Selected` change), `Entered() => bake.Refresh()`. `BakeViewModel(…)` base becomes `("Bake", "Output")`; `Backup` (data) and `BackUpCommand` stay on it.
- Produces: `SettingsViewModel(Workspace workspace, AppSettings settings, IFilePicker? picker = null)` with `public PackageViewModel Packages` (`new PackageViewModel(workspace, picker)`), `Entered() => Packages.Refresh()`.
- DI pages: Devices, Installations, Scan, Show, Bake, Backup (`new BackupPageViewModel(bake)` with `BakeViewModel` registered as a concrete singleton), Settings (with `IFilePicker`).
- Nav item template: `TextBlock Classes="navgroup"` (`GroupHeader`, small SemiBold, secondary brush, visible when not null) above the title; in the narrow `ContainerQuery` `TextBlock.navgroup` is hidden.
- `BackupView.axaml` (DataContext `BackupPageViewModel`): title "Backup" + Help (table), `Bake.Backup.Summary`, entries, "Copy movies from the devices" + Help (table), `Bake.Status`, progress/Cancel while `Bake.IsBusy`.
- `SettingsView.axaml`: units switch, workspace folder, "Packages" + Help (table), choices, "Include music files" + Help ("Export: copies the music files into the package."), "Add the package's devices" + Help ("Import: adds the package's devices and their network addresses to your device list."), Export…, Import…, status.
- `BakeView.axaml`: title + Help (table); "From" box `s`, "To" box `s`, "Frames per second" box with Help "At most; the devices may allow fewer.", movie name; delete-all flyout: one `Border.warning` with "Deletes every movie on these devices, also ones made in the Twinkly app. Those are not backed up and cannot be brought back." and the delete button. `DevicesView.axaml`: test explanation → Help beside its heading; flicker warning → `Border.warning`.
- `docs/USER-GUIDE.md`: screen list and sections follow the navigation — Setup (Devices, Installations), Scan (steps Scan, Correct, Check; Fill gaps on Correct), Show (library, scenes, groups, view and handles, music strip and Music… flyout incl. calibration and beat-and-spectrum tracks, transport with frame step and the shortcut table, property panel sections, mode switch, key strip, "Track:" header), Output (Bake of the open show, Backup), Settings (units, packages); the top bar (installation, show file, undo, lights state) in the rules section; what went (Music page's playing a song without a timeline). `docs/QUICKSTART.md`: screen names updated.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Shell_lists_the_screens_in_groups_and_starts_on_devices()
{
    var shell = Shell();
    Assert.Equal(["Devices", "Installations", "Scan", "Show", "Bake", "Backup", "Settings"], shell.Pages.Select(p => p.Title));
    Assert.Equal(["Setup", null, null, null, "Output", null, null], shell.Pages.Select(p => p.GroupHeader));
    Assert.Equal("Devices", shell.CurrentPage.Title);
}
```

Further tests:
- `ShellViewTests`: wide → 7 items and two visible `navgroup` headers; narrow → headers hidden; Settings at index 6.
- `TextTests.No_screen_shows_a_long_paragraph`: in every `.axaml` under `src/LightShow.App` (source folder via `[CallerFilePath]`, parsed with `XDocument`), each `TextBlock` with a literal `Text` longer than 120 characters sits inside a `Border` with class `warning`; `Help` elements are exempt.
- `TextTests.Labels_carry_no_units_in_brackets`: no literal `Text` or `Content` in those files matches `\((m|s|ms|seconds)\)`.
- `BakeTests`: the packages test (598-612) uses `new SettingsViewModel(_ws, new AppSettings(), picker).Packages`; new `The_backup_page_lists_the_backup_and_copies_from_the_devices`: `BackupPageViewModel` over the bake view model, `Bake.BackUpCommand` → same status as `Backup_says_honestly_what_the_device_does_not_give_out`; `Selected` follows the bake's.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~ViewModelTests|FullyQualifiedName~ShellViewTests|FullyQualifiedName~TextTests|FullyQualifiedName~BakeTests"`. Expected: failures on the page list, `GroupHeader`, `BackupPageViewModel`, long texts.
- [ ] **Step 3: Implement** groups, Backup page, Settings view with packages, the help/warning/unit changes of the table rows owned by this task, then fix whatever long text or bracketed unit `TextTests` still finds elsewhere.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass.
- [ ] **Step 5: Rewrite the guide** (`docs/USER-GUIDE.md`, `docs/QUICKSTART.md`) as listed above; every shortcut and help topic named in the app is in it.
- [ ] **Step 6: Commit** `feat(app): grouped navigation, Backup page, packages in Settings, help instead of paragraphs, user guide for the new layout`.

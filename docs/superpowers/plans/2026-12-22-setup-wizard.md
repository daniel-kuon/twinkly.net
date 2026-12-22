# Setup wizard for new lights (round 9) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A "New lights" page that walks new Twinkly lights from the network to a checked scan in seven steps (Lights, Installation, Speed, Scan, Fix, Check, Done), fixing what it can automatically and saving only at confirmed points.

**Architecture:** One page view model, `SetupWizardViewModel`, owns no device, scan or correction logic: it drives the existing singletons (`DevicesViewModel`, `InstallationItemViewModel`, `ScanPageViewModel` with its `ScanViewModel` and `CorrectionViewModel`) and embeds their views. It switches steps the way `ScanPageViewModel` switches its parts (the step that is left stops its lights first, bounded by a leave wait). New logic goes where the other screens profit too: a color test and firmware note on devices, "put stray LEDs between neighbours" on the Correct step.

**Tech Stack:** .NET 10, Avalonia 12.2.2 (FluentTheme), CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection, xUnit v3 + Avalonia.Headless.XUnit, Microsoft.Extensions.Time.Testing.

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md`, section "Additions round 9 (2026-12-22): setup wizard"; the screens it reuses are in "Additions round 7", "Device and installation management", "Additions, round 3" (frame-rate test) and "Additions, round 4" (filling gaps). The manual flow it replaces is `docs/USER-GUIDE.md` sections 3 and 4.

**Starts after** the running UI review round and `docs/superpowers/plans/2026-12-22-designed-effects.md` have both landed. Before editing any file named below, read it again: line numbers and member names here were taken before those rounds and may have moved. In particular re-read `App.axaml.cs`, `ShellViewModel.cs`, `MainView.axaml`, `DevicesView.axaml`, `DevicesViewModel.cs`, `CorrectionViewModel.cs`, `CorrectionView.axaml`, `ShellViewTests.cs`.

## Global Constraints

- Build `src/LightShow.App.Tests` and `src/LightShow.App.Desktop` with 0 warnings (`TreatWarningsAsErrors` is on); Task 1 also `src/LightShow.Twinkly.Tests`. `dotnet test src/LightShow.App.Tests` (and Task 1: `dotnet test src/LightShow.Twinkly.Tests --filter "FullyQualifiedName!~Hardware"`) pass after every task. A running app may lock the Desktop bin: stop it before building Desktop.
- No new packages.
- No real hardware and no real network in tests: `VirtualDevice`, a fake `DeviceFactory` and a list `IDeviceDiscovery`. A test that builds a shell with `App.ConfigureServices` must override both `IDeviceDiscovery` and `DeviceFactory` (later registration wins), or never search. Anyone checking by hand on the real rig holds `.superpowers/hw.lock` while the lights are in use.
- Lights: opening the wizard lights nothing (the network search lights nothing). Lights come on only after an explicit press (Test colors, the frame-rate test's Start, Capture stop, Fix automatically, Fill gaps, Find camera, On the real lights, Capture and check, Slice on). Every step change, Cancel, leaving the page and closing the app stop what was lit and switch it off; device calls take `DeviceSession.AcquireAsync` as everywhere. The wizard never touches movies (no upload, no delete).
- Network data is untrusted: device names, LED counts and firmware strings are shown as text only, clipped in messages; a device reporting 0 LEDs is refused.
- Copy: sentence case, short labels, units beside values (`TextBlock.unit`), explanations behind `c:Help` ("?", `**bold**`), no full-width paragraphs, safety warnings in `Border.warning`; every warning the wizard composes is at most 120 characters (names cut to 40, line breaks replaced by spaces). Exact copy is in Decisions 9.
- Every number box: `Converter={x:Static c:NumberText.*}` with `UpdateSourceTrigger=LostFocus` (de-DE: comma and point both work).
- Styles only in `src/LightShow.App/App.axaml`; no per-view styles.
- Commit with a pathspec only (`git add <paths>` then `git commit -m ... -- <paths>`), never `git add -A`, never push. Trailer: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

- The Scan view model still holds unsaved stops of another installation when the wizard enters its Scan step: the existing "Leave this installation?" question shows in the embedded Scan view, nothing is lost, and Next stays until the scan of the wizard's installation is saved. Pinned by Task 3 `Unsaved_stops_of_another_installation_are_asked_about_not_lost`.
- A device that answered the search but not on Next (unplugged meanwhile), or one that reports 0 LEDs: Next stays on Lights with the warning, nothing is written. Pinned by Task 2 `Next_on_lights_refuses_a_device_that_does_not_answer_or_has_no_leds`.
- Going back from Fix or Check to Lights and ticking a device off: the installation changes as on the Installations screen (needs a rescan), and Next on Scan refuses the old scan until a new one is saved. Pinned by Task 3 `Changing_devices_after_the_scan_needs_a_new_scan`.
- Leaving the wizard page by the navigation while a step has the lights on (color test, frame-rate test, capture, gap pass): lights off before the next page is entered, and coming back continues on the same step with what was entered. Pinned by Task 2 `Leaving_the_page_switches_off_and_coming_back_continues_there` and Task 3 `Back_during_fix_automatically_switches_the_lights_off_first`.
- A 200-character device name with a line break, and a file error with a long OS message: every warning stays one line of at most 120 characters. Pinned by Task 2 `Every_hint_and_warning_is_at_most_120_characters`.

## Decisions where the spec leaves a choice

1. **Host: a navigation page, not a dialog.** Title "New lights", group "Setup", registered first so it heads the Setup group. A page gets the shell's leave/enter ordering (lights off before the next screen) for free and works in Android's single view, where there are no windows. The wizard is not an `IInstallationPage`: its installation is chosen in step 2, so the top bar hides the picker on it.
2. **Start page.** The shell starts on the first page that is not the wizard, unless the wizard says `IsFirstStart` (device list empty and no installation; a read error counts as not first). One line in `ShellViewModel`: `CurrentPage = Pages.FirstOrDefault(p => p is not SetupWizardViewModel { IsFirstStart: false }) ?? Pages[0];`.
3. **Step bar is display only.** Moving is Back / Next (Next validates); jumping ahead past an unchecked step is not possible and jumping back is Back.
4. **Devices step reuses `DevicesViewModel`** (resolved as itself from DI, same singleton as the Devices page). The search runs once per wizard run on first entering Lights. Found devices are written to the device list at once, as on Devices: they are facts about the network and Cancel keeps them. Default ticks: devices in no installation. Chain order = the order of the device list (registry order), as on the Installations screen.
5. **Firmware through default interface members** on `ILightDevice` (`string? Firmware => null; string? FirmwareNote => null;`): brand-neutral, no change to other devices; `TwinklyDevice` fills them from `fw/version` and `TwinklyProtocol.IsKnown`. An unknown firmware is a note, never a stop. The color format cannot be overridden (the driver encodes by what the controller reports); a wrong color in the color test is fixed in the Twinkly app, the "?" says so.
6. **Color test** = red, green, blue, white, 0.7 s each (`DevicesViewModel.ColorHold`), then off; it also identifies the string. Available on the Devices page too (one button), since the command lives on `DeviceItemViewModel`.
7. **Installation step writes through `InstallationItemViewModel`** (ticking `DeviceChoice.IsOn`), so an existing installation changes exactly as on the Installations screen (kept positions, new LEDs unscanned, calibration dropped, `NeedsRescan`). A new one is first saved empty (`new Installation { Name }`) and then ticked through the same path. Next again updates the same file (`_createdId`), never a second one. Switching from "new" to "existing" after creating deletes the created one only while it is unscanned. Mode (and tree height) are written into the file for a new or unscanned installation only; a scanned one keeps its mode until the new scan is saved.
8. **Shape reaches the scan once.** Next on Installation stores the chosen mode and size; the next entry into the Scan step (after `ScanPage.Entered()`, which loads the installation synchronously) sets `Scan.Mode` and `Scan.TreeHeight` or `Scan.WallWidth`, then forgets them. Resuming (Continue) does not push a shape: the Scan step's own values (from the file or the draft) win.
9. **Copy (exact).** Step labels `1 Lights`, `2 Installation`, `3 Speed`, `4 Scan`, `5 Fix`, `6 Check`, `7 Done`. Page heading "Set up new lights". Hints: Lights "Tick the lights to set up. Test colors shows which string is which."; Installation "Where do these lights hang? Name it and pick its shape."; Speed "Optional: test how fast each controller shows frames. Next skips it."; Scan "Capture the lights with the camera, then save."; Fix "Nothing to fix: every LED was found." or "{n} LEDs need a look. Fix automatically, then check the rest in the list."; Check (tree) "Stand where you did not scan from, then Capture and check." (wall) "Switch the slice on and move it: the lit band should stay clean."; Done "Ready. Pick what to do next.". Warnings: "Tick at least one device."; "'{name}' did not answer. Is it on and on this Wi-Fi?"; "'{name}' reports 0 LEDs. Set its LED count in the Twinkly app, then search again."; "Pick an installation."; "'{name}' is scanned: adding lights means scanning all of it again."; "Capture and save a scan first, or press Scan later."; "The last step is slow to stop. If lights are still on, wait a moment."; "Not saved: {message}" (clipped). Cancel question "Keep '{name}' to finish later, or delete it?" with Keep / Delete / Back. No-camera box (axaml literal, `Border.warning`): "No camera here. Scan on a phone: press Scan later.". Firmware note: "Firmware {version} is new to LightShow: frames or movies may not arrive." (version clipped to 20). Fix-automatically warning (axaml, `Border.warning`): "Lights LEDs one at a time. Keep the camera still where it sees the lights.".
10. **Scan step gate.** Next saves an unsaved solved result (`Scan.SaveCommand`); it moves on only when `!Scan.Unsaved` and the installation file's state is `ScanState.Scanned` (a demo result counts: the user chose it). A question the save raises (demo over a real scan) stays on the step.
11. **Fix automatically** = Fill gaps (only with a camera and gaps) → `PlaceStrays` → Save, one press. Strays = Uncertain or Interpolated LEDs that `GapFillService.AwayFromNeighbours` finds far from their string neighbours; they go onto the line between the nearest Measured/Manual LEDs before and after (the same rule as Interpolate from neighbours), status `Interpolated`, confidence `min(c, 0.3)`, one undo step. Not Manual: they are still guesses and stay red in the list.
12. **Cancel** first stops the current step, then: nothing created by this run → go to Devices at once; created → the question of Decision 9. Delete removes the installation and its stops (`Workspace.DeleteInstallation`) and clears `LastInstallationId` if it pointed there. Either way the wizard resets to Lights and the navigation goes to "Devices". Devices, timings, and an existing installation's saved scan or corrections stay.
13. **Resume.** Wizard state lives in memory for the session (leaving the page and coming back continues). After a restart, step 1 lists **Unfinished** installations (with devices, and `ScanState` not `Scanned`, or a stops draft) with **Continue** → Scan step with that installation (its devices ticked, Installation step set to "existing"). No wizard state file.
14. **No camera.** `hasCamera` = a camera service is registered. Cameras are not listed up front (listing can hang on a stuck webcam); "No camera found" shows in the Scan view's own status when Start camera is pressed. **Scan later** is always on the Scan step; without a camera service the warning box shows too. Done for an unscanned installation adds the package route when there is no camera.
15. **Step switching copies `ScanPageViewModel.SwitchAsync`'s shape** (own `_leaving` task, `LeaveWait`, the newest change wins) instead of extracting a shared helper: that code was just reviewed and is not touched. `ponytail:` comment naming the copy.

---

### Task 1: Device facts and color test

**Files:**
- Modify: `src/LightShow.Core/ILightDevice.cs` (two default members)
- Modify: `src/LightShow.Twinkly/TwinklyDevice.cs` (`ConnectAsync`: keep the version, fill the note)
- Modify: `src/LightShow.App/ViewModels/DevicesViewModel.cs` (`DeviceItemViewModel`: `Firmware`, `FirmwareNote`, `IsConnected`, `TestColorsCommand`; `DevicesViewModel`: `ColorHold`, `TestColorsAsync`, facts set where `Status = "Connected"` is set)
- Create: `src/LightShow.App/Views/FrameRateTestView.axaml`, `FrameRateTestView.axaml.cs` (the frame-rate test's `DataTemplate` content moved out of `DevicesView.axaml`, not copied)
- Modify: `src/LightShow.App/Views/DevicesView.axaml` (use `views:FrameRateTestView`; firmware line and note; "Test colors" beside "Identify (blink)")
- Create: `src/LightShow.App.Tests/TestDevices.cs` (`ListDiscovery` and `FlakyDevice` moved out of `DevicesTests.cs`, `internal sealed`; plus `NotedDevice`)
- Test: `src/LightShow.App.Tests/DevicesTests.cs`, `src/LightShow.Twinkly.Tests/TwinklyDeviceTests.cs`

**Interfaces:**
- Produces (`ILightDevice`):
  ```csharp
  /// <summary>The controller's firmware version, if the driver knows it.</summary>
  string? Firmware => null;
  /// <summary>One line (at most 120 characters) when the driver does not know this firmware; null if it does.</summary>
  string? FirmwareNote => null;
  ```
- Produces (`DeviceItemViewModel`): `string? Firmware { get; }`, `string? FirmwareNote { get; }` (observable, set on every successful connect from the session's device), `bool IsConnected => Status == "Connected"` (raised with `Status`), `IAsyncRelayCommand TestColorsCommand` (CanExecute `!IsBusy`).
- Produces (`DevicesViewModel`): `public TimeSpan ColorHold { get; init; } = TimeSpan.FromSeconds(0.7);`, `internal Task TestColorsAsync(DeviceItemViewModel item)` — same lease, cancellation (`_identify`) and `LeaveAsync` handling as `IdentifyAsync`, owner "Test colors".
- Produces (`TestDevices.cs`): `internal sealed class ListDiscovery(List<DiscoveredDevice> found) : IDeviceDiscovery`, `internal sealed class FlakyDevice(VirtualDevice inner) : ILightDevice` (unchanged), `internal sealed class NotedDevice(VirtualDevice inner, string? firmware, string? note) : ILightDevice` (forwards everything, overrides `Firmware` / `FirmwareNote`).
- Produces (view): `views:FrameRateTestView` with `x:DataType="vm:FrameRateTestViewModel"`.

- [ ] **Step 1: Write the failing tests**

```csharp
// DevicesTests
[Fact] public async Task Test_colors_shows_red_green_blue_white_then_switches_off()
{   // Register(Tree); vm.Selected = item; start item.TestColorsCommand, advance _time by ColorHold until done
    var shown = _tree.SentFrames.Select(f => f[0]).Distinct().ToList();   // every frame is uniform
    Assert.Equal([new Rgb(1, 0, 0), new Rgb(0, 1, 0), new Rgb(0, 0, 1), Rgb.White], shown);
    Assert.True(_tree.IsOff);
}
[Fact] public async Task Leaving_during_the_color_test_switches_the_lights_off()
{   // start, advance one ColorHold, await vm.LeaveAsync()
    Assert.True(_tree.IsOff); Assert.False(item.IsBusy);
}
[Fact] public async Task A_firmware_note_and_version_show_after_connecting()
{   // _net["10.0.0.3"] = new NotedDevice(new VirtualDevice("cc", 10), "3.1.0", "note"); Add by address
    Assert.Equal("3.1.0", item.Firmware); Assert.Equal("note", item.FirmwareNote); Assert.True(item.IsConnected);
}
// TwinklyDeviceTests (existing fake HTTP handler, fw/version answering the given version)
[Theory, InlineData("2.11.0", false), InlineData("3.0.0", true), InlineData("garbage-version-that-is-far-too-long-to-show", true)]
public async Task Connect_reports_the_firmware_and_a_note_only_for_an_unknown_one(string version, bool note)
{
    Assert.Equal(version, device.Firmware);
    Assert.Equal(note, device.FirmwareNote != null);
    Assert.True((device.FirmwareNote?.Length ?? 0) <= 120);
}
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~DevicesTests"` and `dotnet test src/LightShow.Twinkly.Tests --filter "FullyQualifiedName~Connect_reports_the_firmware"`
Expected: build errors (`TestColorsCommand`, `Firmware`, `NotedDevice` not defined).

- [ ] **Step 3: Implement** the members above. Firmware note copy and clipping: Decisions 9. Move the frame-rate `DataTemplate` body into `FrameRateTestView.axaml` unchanged (names such as the fps slider stay, so the existing view tests still find them) and reference it from `DevicesView.axaml`. Show `Firmware` as "fw {version}" in the device detail and `FirmwareNote` as a `TextBlock Classes="hint"` in orange under it, with a `c:Help` beside "Test colors": "Red, green, blue, then white. **Wrong colors**: the LED type is set wrong in the Twinkly app."

- [ ] **Step 4: Run the whole suites**

Run: `dotnet test src/LightShow.App.Tests` and `dotnet test src/LightShow.Twinkly.Tests --filter "FullyQualifiedName!~Hardware"`; build `src/LightShow.App.Desktop`.
Expected: all pass, 0 warnings (the moved frame-rate view tests included).

- [ ] **Step 5: Commit**

```bash
git add src/LightShow.Core/ILightDevice.cs src/LightShow.Twinkly/TwinklyDevice.cs src/LightShow.App/ViewModels/DevicesViewModel.cs src/LightShow.App/Views/FrameRateTestView.axaml src/LightShow.App/Views/FrameRateTestView.axaml.cs src/LightShow.App/Views/DevicesView.axaml src/LightShow.App.Tests/TestDevices.cs src/LightShow.App.Tests/DevicesTests.cs src/LightShow.Twinkly.Tests/TwinklyDeviceTests.cs
git commit -m "feat(app): device firmware note and color test" -m "Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>" -- <the same paths>
```

---

### Task 2: Wizard frame, Lights / Installation / Speed / Done, Cancel, start page

**Files:**
- Create: `src/LightShow.App/Pages/SetupWizardViewModel.cs`, `src/LightShow.App/Pages/SetupWizardView.axaml`, `SetupWizardView.axaml.cs`
- Modify: `src/LightShow.App/App.axaml.cs` (`ConfigureServices`: `DevicesViewModel` registered as itself and as a page; the wizard registered as the first page)
- Modify: `src/LightShow.App/ViewModels/ShellViewModel.cs` (start page, Decision 2)
- Modify: `src/LightShow.App/ViewModels/InstallationsViewModel.cs` (`internal static ScanState StateOf(Installation)`; `ScanState` uses it)
- Modify: `src/LightShow.App/Views/MainView.axaml` (`DataTemplate` for `p:SetupWizardViewModel` before the placeholder)
- Test: `src/LightShow.App.Tests/SetupWizardTests.cs` (new), `src/LightShow.App.Tests/ShellViewTests.cs` (8 pages: `ItemCount` 8, Settings index 7, Backup index 6; group headers unchanged)

**Interfaces:**
- Consumes: Task 1 (`IsConnected`, `TestColorsCommand`, `FrameRateTestView`, `ListDiscovery`); existing `DevicesViewModel` (`Items`, `Entered`, `DiscoverCommand`, `DiscoverCancelCommand`, `AddCommand`, `NewAddress`, `Notice`, `Test`, `CloseTestCommand`, `LeaveAsync`), `DeviceItemViewModel.ConnectCommand/TestCommand/Name/Info/Status`, `InstallationItemViewModel(Workspace, string, Installation, DeviceRegistry, Action<string?>?)` with `Devices` (`DeviceChoice.IsOn`), `Name`, `Installation`; `InstallationChoice.Reload(...)`; `ScanPageViewModel` (`Step`, `IsSwitching`, `Entered`, `LeaveAsync`, `Scan`, `Correction`).
- Produces (`SetupWizardViewModel.cs`, namespace `LightShow.App.Pages`):
  ```csharp
  public enum SetupStep { Lights, Installation, Speed, Scan, Fix, Check, Done }

  public sealed partial class SetupDevice(DeviceItemViewModel item, bool use) : ObservableObject
  {
      public DeviceItemViewModel Item => item;
      [ObservableProperty] public partial bool Use { get; set; } = use;
  }

  public sealed partial class SetupWizardViewModel : PageViewModel   // base("New lights", "Setup")
  {
      public SetupWizardViewModel(Workspace workspace, AppSettings settings, DevicesViewModel devices, ScanPageViewModel scanPage,
          bool hasCamera, Action<string>? navigate = null);
      public TimeSpan LeaveWait { get; init; }                 // 5 s
      public bool IsFirstStart { get; }                        // Decision 2, read in the constructor
      public DevicesViewModel Devices { get; }
      public ScanPageViewModel ScanPage { get; }
      public bool HasCamera { get; }
      [ObservableProperty] public partial SetupStep Step { get; private set; }
      public IReadOnlyList<SetupStep> Steps { get; }
      public static FuncValueConverter<SetupStep, string> StepLabel { get; }   // "1 Lights" … "7 Done"
      public bool IsSwitching { get; }                         // own switch || ScanPage.IsSwitching
      public bool CanGo { get; }                               // !IsSwitching && !ScanPage.Scan.IsBusy && !Devices.DiscoverCommand.IsRunning
      public bool IsLights { get; } public bool IsInstallation { get; } public bool IsSpeed { get; }
      public bool IsScan { get; } public bool IsFixOrCheck { get; } public bool IsDone { get; }
      public string Hint { get; }                              // Decisions 9
      [ObservableProperty] public partial string? Warning { get; private set; }
      public ObservableCollection<SetupDevice> Lights { get; }
      public IEnumerable<DeviceItemViewModel> Ticked { get; }  // Lights.Where(Use).Select(Item), list order
      [ObservableProperty] public partial bool IsNew { get; set; } = true;
      [ObservableProperty] public partial string Name { get; set; } = "";
      public ObservableCollection<InstallationChoice> Existing { get; }
      [ObservableProperty] public partial InstallationChoice? ExistingChoice { get; set; }
      [ObservableProperty] public partial ScanMode Mode { get; set; } = ScanMode.Tree3D;
      public int ModeIndex { get; set; }                       // 0 tree, 1 wall, as ScanViewModel
      [ObservableProperty] public partial double TreeHeight { get; set; } = 2.0;   // clamped 0.1..50 m
      [ObservableProperty] public partial double WallWidth { get; set; } = 1.0;    // clamped 0.1..50 m
      public string? InstallationId { get; }                   // set by Next on Installation
      [ObservableProperty] public partial string Summary { get; private set; } = "";   // Done
      [ObservableProperty] public partial string? ConfirmText { get; private set; }    // Cancel question
      // Commands: NextCommand (async), BackCommand (async), CancelCommand (async), KeepCommand, DeleteCommand, DismissCommand,
      //           ScanLaterCommand (async), OpenShowCommand, OpenScanCommand, RestartCommand (async)
      internal static string Clip(string text, int max);       // one line, at most max chars, "…" when cut
  }
  ```
  Task 3 adds `FixAllCommand` and the Scan/Fix/Check rules; Task 4 adds `Unfinished` and `ContinueCommand`.

- [ ] **Step 1: Write the failing tests** (`SetupWizardTests`, fixture: temp workspace, `FakeTimeProvider`, `_net` address → device, `ListDiscovery`, one `DeviceSession` over `_net`, `OutputEngine(session, _time, a => a())`, `DevicesViewModel(_ws, session, discovery, _time)`, `ScanPageViewModel` built as `ScanPageTests.Page()` does, `_navigated` list as `navigate`; an `Until` helper that advances `_time` as in `ScanPageTests`)

```csharp
[Fact] Entering_searches_and_ticks_only_devices_in_no_installation
    // registry: "aa" member of installation "x"; discovery finds aa (10.0.0.1) and bb (10.0.0.2)
    Assert.Equal(["aa", "bb"], w.Lights.Select(l => l.Item.Info.Id)); Assert.False(w.Lights[0].Use); Assert.True(w.Lights[1].Use);
    Assert.All(_net.Values.OfType<VirtualDevice>(), d => Assert.Empty(d.SentFrames));   // nothing lit
[Fact] Next_on_lights_refuses_a_device_that_does_not_answer_or_has_no_leds
    // no tick → "Tick at least one device."; bb removed from _net → "'bb' did not answer. Is it on and on this Wi-Fi?"
    // a VirtualDevice with 0 LEDs → "'zero' reports 0 LEDs. Set its LED count in the Twinkly app, then search again."
    Assert.Equal(SetupStep.Lights, w.Step); Assert.Empty(_ws.InstallationIds());
[Fact] Next_on_installation_creates_one_installation_and_shares_it
    Assert.Equal("bb", w.Name);                                        // first ticked device's name
    // Next → one id; devices in list order; LastInstallationId == InstallationId; file Mode == Tree3D, Height == 2.0
    // Back, Name = "Tree", Next → still one id (same), name "Tree"
[Fact] Adding_to_a_scanned_installation_warns_and_needs_a_rescan
    // existing "A" scanned (as ScanPageTests.Scanned); IsNew = false; ExistingChoice = A
    Assert.Equal("'A' is scanned: adding lights means scanning all of it again.", w.Warning);
    // Next → NeedsRescan, the old LEDs keep their positions, the new device's LEDs follow at the end
[Fact] Choosing_existing_after_creating_deletes_the_unscanned_created_one
[Fact] Leaving_a_step_switches_off_what_it_lit_before_the_next_is_entered
    // Lights: start Test colors (not awaited); Next → when Step == Installation and !IsSwitching: device.IsOff
[Fact] Speed_step_opens_the_frame_rate_test_in_place_and_back_closes_it
    // item.TestCommand → Devices.Test != null; Back → Devices.Test == null, device.IsOff
[Fact] Leaving_the_page_switches_off_and_coming_back_continues_there
    // on Speed with the test started: await w.LeaveAsync() → off; w.Entered() → Step == Speed, Name and ticks kept
[Fact] Scan_later_ends_on_done_with_a_summary
    Assert.Equal(SetupStep.Done, w.Step); Assert.Contains("Not scanned yet.", w.Summary);
[Fact] Cancel_before_anything_was_written_ends_without_asking
    Assert.Null(w.ConfirmText); Assert.Equal(["Devices"], _navigated); Assert.Equal(SetupStep.Lights, w.Step);
[Fact] Cancel_after_creating_asks_keep_or_delete
    // Keep → file stays; again with Delete → file, stops and draft gone, settings.LastInstallationId == null; both navigate "Devices"
[Fact] Every_hint_and_warning_is_at_most_120_characters
    // a device named new string('N', 200) + "\nx"; trigger each warning of Decisions 9 and a save error
    // (installations folder made read-only or replaced by a file); visit every step: Hint and Warning ≤ 120, no '\n'
[AvaloniaFact] First_start_opens_the_wizard_otherwise_devices
    // App.ConfigureServices(ws, settings) + fake IDeviceDiscovery + fake DeviceFactory → ShellViewModel
    // empty workspace → CurrentPage is SetupWizardViewModel; with one registry device → DevicesViewModel
[AvaloniaFact] Size_box_takes_comma_and_point
    // de-DE; SetupWizardView in a Window; "SizeBox" (the visible one) "1,5" → TreeHeight 1.5; "2.5" → 2.5; "0" → 0.1
[AvaloniaTheory, InlineData(SetupStep.Lights), InlineData(SetupStep.Installation), InlineData(SetupStep.Speed), InlineData(SetupStep.Done)]
Screenshot_of_the_setup_wizard_step(SetupStep step)
    // skip unless TestAppBuilder.Renders; shell over fakes, 1400 x 860 MainView, two devices found, drive Next to `step`
    // (Done via Scan later); save .superpowers/sdd/2026-12-22-setup-wizard/<step>.png (create the folder); file > 10_000 bytes
    // AvaloniaTheory comes with Avalonia.Headless.XUnit; if the referenced version lacks it, one [AvaloniaFact] per step instead
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~SetupWizardTests"`
Expected: build errors (`SetupWizardViewModel` not defined).

- [ ] **Step 3: Implement the view model.**
  - Switching (Decision 15): `private async Task GoAsync(SetupStep to)` leaves the current step, waits at most `LeaveWait` (timeout → the "slow to stop" warning), then enters `to` unless another `GoAsync` started meanwhile. Leave: Lights → `Devices.DiscoverCancelCommand`, `await Devices.LeaveAsync()`; Speed → `await Devices.CloseTestCommand.ExecuteAsync(null)`; Scan/Fix/Check → if `to` is also one of them, set `ScanPage.Step` (Scan → `ScanStep.Scan`, Fix → `Correct`, Check → `Check`) and let it switch, else `await ScanPage.LeaveAsync()`. Enter: Lights → `Devices.Entered()`, rebuild `Lights` keeping ticks, first time per run `Devices.DiscoverCommand` (new items arriving through `Devices.Items.CollectionChanged` are added, ticked by Decision 4); Installation → `InstallationChoice.Reload(Existing, ws)`, default `Name` (Decision 9 copy rules, until the user edits it); Scan/Fix/Check from outside → set `ScanPage.Step`, `ScanPage.Entered()`, then the pending shape (Decision 8); Done → `Summary`.
  - The "is scanned" warning shows only when an existing, scanned installation is chosen and a ticked device is not yet a member.
  - Next per step: Lights → warnings of Decisions 9 in that order, then `await item.ConnectCommand.ExecuteAsync(null)` for each ticked one, stay if any `!IsConnected` or `Info.PixelCount <= 0`. Installation → Decision 7 (`"Pick an installation."` when existing and none chosen; file errors → `"Not saved: …"`), `settings.LastInstallationId = id`. Speed → Scan. Scan/Fix/Check → Task 3 (here: Next moves on). Back: previous step; disabled on Lights and Done.
  - `ScanLater` → Done. Summary lines (each its own line): `"'{name}': {devices} devices, {leds} LEDs."`; `"{m} measured, {u} uncertain, {i} not seen, {h} by hand."` or `"Not scanned yet."`; `"Speed tested: {k} of {n} devices."`.
  - Cancel / Keep / Delete / Dismiss: Decision 12. Restart: reset to Lights and forget `InstallationId`, `_createdId`, the search flag and the pending shape. OpenShow → navigate "Show"; OpenScan → `ScanPage.Step = ScanStep.Scan`, navigate "Scan".
- [ ] **Step 4: Implement the view** `SetupWizardView.axaml`: heading "Set up new lights" + `c:Help` ("Walks new lights from the network to a checked scan. **Nothing lights** until you press a button that says so."); the step bar (`ItemsControl` over `Steps` with `StepLabel`, `IsHitTestVisible="False"`, current step bold via a `Classes.current` binding on equality with `Step`); `Hint` (`Classes="hint"`); `Warning` (`Classes="error"`); `ConfirmText` bar with Keep / Delete / Back as `MainView`'s question bar; one `Panel` per step bound to `IsLights` …: Lights = Search, Cancel, address box + Add, `Devices.Notice`, a list of rows (tick, name `TextBox` bound to `Item.Name`, `Item.Summary`, "fw" + `Item.Firmware`, `Item.FirmwareNote`, Test colors, `Item.Status`); Installation = New / Existing radio, name box or `Existing` combo, Tree / Wall (as `ScanView`'s mode choice), `SizeBox` (`NumberText.Two`, LostFocus) with unit "m" for the shown mode, `c:Help` on the size ("Height of the lit part of the tree, or width of the lit area. The scan is scaled to it."); Speed = `Ticked` rows (name, `TimingText`, Test…) or `views:FrameRateTestView` bound to `Devices.Test` when not null; Scan = `p:ScanView DataContext="{Binding ScanPage.Scan}"` + Scan later; Fix/Check = `p:CorrectionView DataContext="{Binding ScanPage.Correction}"`; Done = `Summary` + Open Show, Scan screen, Set up more lights. Bottom bar: Cancel left, Back and Next right, `IsEnabled="{Binding CanGo}"`; Next hidden on Done. Only one 3D view is visible at a time.
- [ ] **Step 5: Wire it.** `ConfigureServices`: `.AddSingleton<DevicesViewModel>()`, then the wizard page first (`new SetupWizardViewModel(workspace, settings, s.GetRequiredService<DevicesViewModel>(), s.GetRequiredService<ScanPageViewModel>(), s.GetService<ICameraSource>() != null, title => s.GetRequiredService<ShellViewModel>().NavigateCommand.Execute(title))`), then `.AddSingleton<PageViewModel>(s => s.GetRequiredService<DevicesViewModel>())` in place of today's Devices registration. Shell start page per Decision 2. `MainView.axaml` template. Update `ShellViewTests` counts.
- [ ] **Step 6: Run the suite**

Run: `dotnet test src/LightShow.App.Tests`; build `src/LightShow.App.Desktop`; then `LIGHTSHOW_RENDER=1 dotnet test src/LightShow.App.Tests --filter Screenshot_of_the_setup_wizard_step` and look at the four pictures.
Expected: all pass, 0 warnings, the pictures show each step without clipped or overlapping controls.

- [ ] **Step 7: Commit** (pathspec: the files of this task) with `-m "feat(app): setup wizard frame with lights, installation, speed and done steps"` and the trailer.

---

### Task 3: Scan, Fix and Check steps; put strays between neighbours

**Files:**
- Modify: `src/LightShow.App/Pages/SetupWizardViewModel.cs` (Scan gate, `FixAllCommand`, Fix and Check hints, no-camera summary)
- Modify: `src/LightShow.App/Pages/SetupWizardView.axaml` (no-camera box on Scan; Fix header: count, Fix automatically + Cancel, the amber warning)
- Modify: `src/LightShow.App/Pages/CorrectionViewModel.cs` (`NeedsALook`, `PlaceStraysCommand`, shared `Between`)
- Modify: `src/LightShow.App/Pages/CorrectionView.axaml` (button "Put strays between neighbours" + `c:Help` under the LEDs list, Correct step only)
- Test: `src/LightShow.App.Tests/CorrectionTests.cs`, `src/LightShow.App.Tests/SetupWizardTests.cs`

**Interfaces:**
- Consumes: Task 2's `SetupWizardViewModel`, `SetupStep`, `InstallationsViewModel.StateOf`; `ScanViewModel` (`Demo`, `AddStopCommand`, `SaveCommand`, `HasResult`, `Unsaved`, `ConfirmText`, `Mode`, `TreeHeight`, `WallWidth`); `CorrectionViewModel` (`FillGapsCommand`, `FillGapsCancelCommand`, `SaveCommand`, `IsDirty`, `IsTree`, `Summary`, `UndoCommand`); `GapFillService.Gaps`, `GapFillService.AwayFromNeighbours(leds, ids, factor, at)`.
- Produces (`CorrectionViewModel`):
  ```csharp
  /// <summary>How many LEDs are uncertain or interpolated (the "Needs a look" filter).</summary>
  [ObservableProperty] public partial int NeedsALook { get; private set; }   // set in Display(rows: true)
  /// <summary>Decision 11; one undo step; Status says how many moved and how many were left.</summary>
  [RelayCommand] private void PlaceStrays();
  /// <summary>Where Interpolate from neighbours would put the LED, or null without a Measured/Manual LED on both sides on its string.</summary>
  private static Vector3? Between(IReadOnlyList<Led> leds, int index);   // Interpolate uses it too
  ```
  Status copy: `"{moved} stray LEDs put between their neighbours."` + (left > 0 ? `" {left} left: no measured LED on both sides."` : "") or `"No stray LEDs."`.
- Produces (`SetupWizardViewModel`): `IAsyncRelayCommand FixAllCommand` with `FixAllCancelCommand` (`IncludeCancelCommand = true`).

- [ ] **Step 1: Write the failing tests**

```csharp
// CorrectionTests: 20 LEDs on one string at (i * 0.1, 0, 0), all Measured; LED 10 Uncertain at (1, 3, 0); LED 5 Uncertain at (0.5, 0.01, 0)
[Fact] Place_strays_moves_far_leds_between_neighbours_in_one_undo_step
    vm.PlaceStraysCommand.Execute(null);
    Assert.Equal(new Vector3(1, 0, 0), inst.Leds[10].Position); Assert.Equal(LedStatus.Interpolated, inst.Leds[10].Status);
    Assert.True(inst.Leds[10].Confidence <= 0.3f);
    Assert.Equal(new Vector3(0.5f, 0.01f, 0), inst.Leds[5].Position);                       // near its neighbours: kept
    vm.UndoCommand.Execute(null); Assert.Equal(new Vector3(1, 3, 0), inst.Leds[10].Position);
    Assert.Equal("1 stray LEDs put between their neighbours.", vm.Status);
[Fact] Needs_a_look_counts_uncertain_and_interpolated   // ScanPageTests.Scanned → 2
// SetupWizardTests (wall, demo scan on a 60-LED VirtualDevice)
[Fact] Next_on_scan_pushes_the_shape_from_step_two          // Wall, WallWidth 1.5 → Scan.Mode == Wall2D, Scan.WallWidth == 1.5
[Fact] Next_on_scan_saves_an_unsaved_result_and_stays_without_one
    // no stop: Next → "Capture and save a scan first, or press Scan later.", Step == Scan
    // Scan.Demo = true; AddStop; Next → file StateOf == Scanned, !Scan.Unsaved, Step == Fix
[Fact] Unsaved_stops_of_another_installation_are_asked_about_not_lost
    // the Scan VM holds an unsaved demo stop on installation "b"; the wizard enters Scan for its own installation
    Assert.NotNull(scanPage.Scan.ConfirmText); /* Next stays on Scan */ Assert.True(scanPage.Scan.Unsaved);
[Fact] Changing_devices_after_the_scan_needs_a_new_scan
    // scanned via demo; Back to Lights, tick a second device, Next on Lights, Installation, Speed → Scan: Next warns, Step == Scan
[Fact] Fix_automatically_places_strays_and_saves_without_a_camera
    // hasCamera false; save the CorrectionTests installation; Lights: tick only its device; Installation: existing, it; Next to Fix
    await w.FixAllCommand.ExecuteAsync(null);
    Assert.Equal(LedStatus.Interpolated, _ws.LoadInstallation(id).Leds[10].Status);   // saved
    Assert.Empty(device.SentFrames);                                                 // nothing lit
[Fact] Fix_automatically_fills_gaps_with_the_camera
    // reuse the fake camera of GapFillTests (move it to TestDevices.cs if it is private); a wall with one Interpolated LED
    // → placed, saved, device.IsOff at the end
[Fact] Back_during_fix_automatically_switches_the_lights_off_first
    // start FixAll with the camera fake holding frames; Back → when Step == Scan and !IsSwitching: device.IsOff, FillGaps not running
[Fact] Fix_and_check_hints_follow_the_installation
    // no gaps → "Nothing to fix: every LED was found."; 2 → "2 LEDs need a look. Fix automatically, then check the rest in the list."
    // Check on a wall → the wall hint; on a tree → the tree hint
[Fact] Without_a_camera_scan_later_ends_with_the_package_route
    Assert.Contains("package", w.Summary);
// Screenshot theory of Task 2: add InlineData(SetupStep.Scan), InlineData(SetupStep.Fix), InlineData(SetupStep.Check)
// (reach them with the wall demo scan; Fix with one LED made Uncertain far away so the list is not empty)
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~SetupWizardTests|FullyQualifiedName~CorrectionTests"`
Expected: build errors (`PlaceStraysCommand`, `NeedsALook`, `FixAllCommand` not defined).

- [ ] **Step 3: Implement `CorrectionViewModel`**: extract `Between` from `Interpolate`; `PlaceStrays` per Decision 11 with `at: i => candidates.Contains(i) ? leds[i].Position : null` (so candidates count as placed for the distance test, their neighbours do not), one `Apply` over the movable ones. `NeedsALook` in `Display(rows: true)`. Button and `c:Help` ("Uncertain or unseen LEDs **far from their neighbours** go onto the line between them. They stay red: check them.") in `CorrectionView.axaml`, Correct step only.
- [ ] **Step 4: Implement the wizard rules**: Scan gate (Decision 10); `FixAll` (Decision 11: `FillGapsCommand` only if `HasCamera` and `GapFillService.Gaps(...)` is not empty — read the installation from the workspace after saving pending corrections; then `PlaceStraysCommand`; then `SaveCommand` if `IsDirty`); `FixAllCancel` → `Correction.FillGapsCancelCommand`; leaving Fix cancels it (the `ScanPage` step change already ends a pass; await `FixAllCommand.ExecutionTask` in the leave). Next on Fix saves pending corrections. Fix hint follows `Correction.NeedsALook` (PropertyChanged), Check hint follows `Correction.IsTree`. Summary for an unscanned installation without a camera adds `"Move it to a phone with a package (Settings), scan there, move it back."`. View: the no-camera `Border Classes="warning"` on Scan (`IsVisible="{Binding !HasCamera}"`); Fix header with `NeedsALook`, Fix automatically, Cancel and its `Border.warning` (Decisions 9).
- [ ] **Step 5: Run the suite and the pictures**

Run: `dotnet test src/LightShow.App.Tests`; build `src/LightShow.App.Desktop`; `LIGHTSHOW_RENDER=1 dotnet test src/LightShow.App.Tests --filter Screenshot_of_the_setup_wizard_step`.
Expected: all pass, 0 warnings; seven pictures, Scan/Fix/Check show the embedded views with the wizard's bar.

- [ ] **Step 6: Commit** (pathspec) with `-m "feat(app): setup wizard scan, fix and check steps; put stray LEDs between neighbours"` and the trailer.

---

### Task 4: Entry points, resume, user guide

**Files:**
- Modify: `src/LightShow.App/Pages/SetupWizardViewModel.cs` (`Unfinished`, `ContinueCommand`)
- Modify: `src/LightShow.App/Pages/SetupWizardView.axaml` (Unfinished row on Lights)
- Modify: `src/LightShow.App/Views/DevicesView.axaml`, `src/LightShow.App/Views/MainView.axaml` (Installations template): button `Name="SetupButton"` "Set up new lights…"
- Modify: `docs/USER-GUIDE.md` (navigation table row; new "### New lights (set-up wizard)" at the start of section 3; first start; Troubleshooting line "No camera on this computer")
- Test: `src/LightShow.App.Tests/SetupWizardTests.cs`

**Interfaces:**
- Consumes: Task 2/3 wizard; `InstallationsViewModel.StateOf`; `Workspace.LoadStops(id, draft: true)`.
- Produces (`SetupWizardViewModel`):
  ```csharp
  /// <summary>Installations with devices that are not scanned, need a rescan, or have a stops draft; filled on entering Lights.</summary>
  public ObservableCollection<InstallationChoice> Unfinished { get; }
  [ObservableProperty] public partial InstallationChoice? UnfinishedChoice { get; set; }
  /// <summary>Decision 13: ticks its devices, sets the Installation step to "existing" with it, shares it, goes to Scan without a pending shape.</summary>
  [RelayCommand] private Task Continue();
  ```
- The buttons bind `Command="{Binding $parent[views:MainView].((vm:ShellViewModel)DataContext).NavigateCommand}" CommandParameter="New lights"`; no view model change. Outside a `MainView` (view tests) the button does nothing.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] Unfinished_lists_installations_that_still_need_a_scan
    // "a" scanned, "b" unscanned with a device, "c" no devices, "d" scanned + NeedsRescan, "e" scanned with a draft file
    Assert.Equal(["b", "d", "e"], w.Unfinished.Select(u => u.Id).Order());
[Fact] Continue_goes_to_scan_with_that_installation
    Assert.Equal(SetupStep.Scan, w.Step); Assert.Equal("b", scanPage.Scan.Selected!.Id); Assert.Equal("b", _settings.LastInstallationId);
    Assert.False(w.IsNew); Assert.Equal("b", w.ExistingChoice!.Id);
    // its mode in the Scan VM is untouched by the wizard (Decision 8)
[AvaloniaFact] Set_up_new_lights_on_devices_and_installations_opens_the_wizard
    // shell over fakes in MainView; navigate "Devices", click SetupButton → CurrentPage is SetupWizardViewModel; same from "Installations"
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~SetupWizardTests"`
Expected: build errors (`Unfinished`, `ContinueCommand` not defined) and the button test failing.

- [ ] **Step 3: Implement** `Unfinished` (read errors skip that installation), `Continue`, the Lights row ("Unfinished" combo + Continue, visible when not empty, `c:Help`: "Lights set up earlier but **not scanned yet**. Continue goes straight to the scan."), the two buttons.
- [ ] **Step 4: Write the user guide**: the table row (`| **Setup** | **New lights** | A wizard from new lights to a checked scan. |`, Devices and Installations rows lose the group cell), the new subsection (the seven steps in one line each, what Cancel keeps, Continue, Scan later and the phone route, which presses light the string), "Starting the app the first time opens New lights" under section 1, and the Troubleshooting line. Short sentences; no new screenshots in the guide.
- [ ] **Step 5: Run the suite**

Run: `dotnet test src/LightShow.App.Tests`; build `src/LightShow.App.Desktop`.
Expected: all pass (TextTests included), 0 warnings.

- [ ] **Step 6: Commit** (pathspec, guide included) with `-m "feat(app): set up new lights from Devices and Installations, continue unfinished set-ups, user guide"` and the trailer.

# LightShow user guide

LightShow drives Twinkly strings from positions it measures with a camera: scan where every LED is, build effects
and timelines on those positions, play them live (with music) or store them on the controllers.

Screens, in the order of the navigation (left side on a wide window, bottom tabs on a phone). The small grey words
in the navigation are groups:

| Group | Screen | What it is for |
| --- | --- | --- |
| **Setup** | **New lights** | A wizard from new lights to a checked scan. |
| | **Devices** | The controllers, their addresses, the frame-rate test. |
| | **Installations** | Which devices hang together (the tree, the wall), device groups. |
| – | **Scan** | One camera picture from the start to the last missing LED. **Advanced** has the single steps **1 Scan**, **2 Fix**, **3 Check**. |
| – | **Show** | Effects, scenes, the timeline with its music, and the properties of what is selected. |
| **Output** | **Bake** | Stores a stretch of the open show on the controllers as a movie. |
| | **Backup** | The movies baked so far, and copying movies from the devices. |
| – | **Settings** | Units, the workspace folder, packages (export and import). |

Earlier versions had separate Correct, Effects, Timeline and Music screens. Fix (once called Correct) is now a step of **Scan** under **Advanced**;
Effects, Timeline and Music are one screen, **Show**.

On a phone the **Advanced** steps of Scan scroll as one page: the side column first, then the camera picture and
the 3D view below it. On Show, the side panels fold away on a small window (see Show).

### The top bar

Above every screen:

- **Installation**: the installation every screen works on. Pick it once; Scan, Show, Bake and Backup all use it.
  It is not shown on screens that need none (New lights, Devices, Installations, Settings).
- Show file (on Show and Bake): the show's name, **Save**, **New**, the list of saved shows and **Open**. What
  Save or Open did, or why it failed, is shown beside them.
- **Undo** / **Redo** (on Show): see Show, "The show file, autosave and undo".
- **Lights on** / **Lights off** at the right: on while a show, a preview or a check plays on the real lights.
  While they are on, **Turn off** beside it stops what plays and switches the lights off. Scan patterns, Identify,
  Test colors and the frame-rate test light LEDs on their own and do not show here. If the app crashed or was
  killed, **Turn off** is not there: use `--off <ip>` (section 1).

### Help markers

A small round **?** beside a heading, a field or a button explains it. Hover over it, or click or tap it: then
the text stays until you click somewhere else. The screens carry no long explanations; they are behind the **?**.
Only safety warnings stay in view, in an amber box (flashing patterns, deleting all movies).

### Rules that hold everywhere

- Starting the app never lights anything. Lights come on only when you press something that says so (Identify,
  Test colors, Start camera, Capture this view, ▶, Preview, a click in the effect list, "On the real lights",
  Start calibration, Bake). **On the real lights** is one checkbox (on Show, Fix and Check): it also plays on the
  lights, not only in the view.
- Leaving a screen stops what that screen lit and switches the lights off; so does going to another step of Scan,
  and going from a scene to the timeline (or back) on Show. Closing the window does the same (it can take a few
  seconds). Killing the process does not: use `--off`.
- Errors do not pop up; they appear in the status line at the bottom of the screen or in red/orange at the top.
- A value's unit (s, m, %, ms, fps) stands beside its box, not in the label.
- Every slider shows its value as a number beside it; type there for an exact value and press Enter or click
  elsewhere. A number outside the slider's range is brought back into it (an effect parameter's box takes any value
  and its slider grows). The mouse wheel over a slider changes it
  instead of scrolling the page: up (or the tilt wheel to the right) raises it, down (or left) lowers it, one
  notch a hundredth of the slider's range, or one step on sliders that move in steps (frames per second, exposure).
  At the end of the slider the wheel scrolls the page again.
- Number boxes (beside sliders, keyframe times and values, the music range, mask numbers, clip start, length and
  fades, show length, frames per second, scan sizes) take what you typed when you press Enter or click elsewhere.
  A point always works as the decimal point, and so does your language's comma. Text that is no number (also
  `NaN`, `Infinity` or a number too large to store) is not taken: the value stays as it was.

## 1. Build and run

### Desktop (Windows, Linux)

Needs the .NET 10 SDK.

```
dotnet run --project src/LightShow.App.Desktop
```

Webcam access is DirectShow on Windows and V4L2 on Linux. The fixed-exposure slider works on Windows only.

Starting the app the first time opens **New lights** (section 3): with no device and no installation saved, the
wizard is the first screen. It searches the network and lights nothing. Later starts open **Devices**.

### Android (sideload)

Needs the Android workload (`dotnet workload install android`) and an Android 7.0+ phone (API 24) with USB debugging.

```
dotnet build src/LightShow.App.Android -c Release -f net10.0-android
adb devices
adb install -r src/LightShow.App.Android/bin/Release/net10.0-android/net.lightshow.app-Signed.apk
```

- Without building: the GitHub Action **Android APK** builds one for every pull request and every change of `main` under
  `src/` (or by hand: Actions, Android APK, Run workflow). Open the run on GitHub, signed in, and download
  `lightshow-<number>.apk` under Artifacts.
- Android installs an update only if it is signed with the same key as the app on the phone; else uninstall first, which
  deletes the app's data. The Action signs with the key in the repository secret `ANDROID_DEBUG_KEYSTORE` (the
  `debug.keystore` of the PC that builds the app, as base64); without it, and for pull requests that are not the repository owner's, every APK has a new
  key. On that PC, in
  PowerShell:

  ```
  [Convert]::ToBase64String([IO.File]::ReadAllBytes("$env:LOCALAPPDATA\Xamarin\Mono for Android\debug.keystore")) | gh secret set ANDROID_DEBUG_KEYSTORE --repo daniel-kuon/twinkly.net
  ```

- App id `net.lightshow.app`, label "LightShow". `adb uninstall net.lightshow.app` removes it together with its data.
- For a debug build let the SDK deploy it: `dotnet build src/LightShow.App.Android -f net10.0-android -t:Install`.
  A Debug APK copied by hand with `adb install` may not start, because Debug builds can leave the assemblies out of
  the APK (fast deployment).
- The app asks for the camera permission when the camera is first started. The phone must be on the same Wi-Fi as
  the controllers.
- `adb logcat -s DOTNET AndroidRuntime` shows crashes.

### Command line (desktop, no window)

```
dotnet run --project src/LightShow.App.Desktop -- --scan <ip> [width m] [hold ms, 400+] [brightness 0..1] [camera index] [exposure|auto] [--dump <folder>]
dotnet run --project src/LightShow.App.Desktop -- --decode <dump folder> <led count>
dotnet run --project src/LightShow.App.Desktop -- --fill-gaps <installation name or id> [camera index] [exposure|auto] [hold ms] [--save]
dotnet run --project src/LightShow.App.Desktop -- --cameras
dotnet run --project src/LightShow.App.Desktop -- --off <ip>
```

| Flag | What it does |
| --- | --- |
| `--scan` | A wall (2D) scan of one device, saved as an installation that is just that device (reused if it exists). Defaults: 1.0 m, `400+`, 0.5, camera 0, exposure -8. `400+` = hold 400 ms for the two reference pictures, then take each picture as soon as the camera shows the change; a plain number holds that long for every picture. |
| `--dump <folder>` | With `--scan`: saves every captured picture and the decoder statistics. |
| `--decode` | Runs the decoder again on a dump folder (no lights, no camera), prints why LEDs were dropped, writes `decoded.csv`. |
| `--fill-gaps` | Fills the gaps of a saved scan (see Scan, Advanced, Step 2, Filling gaps) and prints what was placed and why the rest was left. Defaults: camera 0, exposure -8, hold 400 ms. Nothing is written without `--save`; with it the installation is saved if every placed LED lies where its string neighbours are, and the file as it was before the first such save is kept beside it as `<id>.json.before-gaps` (later passes do not replace it; delete it to start a new one). **Ctrl+C** ends the pass and switches the lights off. |
| `--cameras` | Lists the cameras by index. One shown with 0 formats is busy or stuck. |
| `--off` | Switches a device off, e.g. after a killed scan. |

## 2. Workspace: where things are saved

`Documents\LightShow` by default; the environment variable `LIGHTSHOW_WORKSPACE` picks another folder. On Android it
is the app's own files folder (not visible in a file manager: use packages to move things). The **Settings** screen
shows the path.

| Path | Content |
| --- | --- |
| `devices.json` | The device list: name, address, LED count, color format, output mode, frame timing. |
| `installations/<id>.json` | One installation: its devices, groups, LED positions and status, camera calibration. |
| `installations/<id>.stops.json` | The camera views of its saved scan (so a view can be added later). |
| `installations/<id>.stops.draft.json` | Views captured but not saved yet. |
| `shows/<name>.show.json` | A show: scenes, timelines, groups, palettes. |
| `presets.json` | Your effect presets, for every show. |
| `music/` | Music analysis (by content hash); on Android also copies of the picked music files. |
| `cache/decoded/` | WAV copies of m4a/aac/mp4 songs (`<hash>.wav` and a note beside each). Safe to delete. |
| `backup/` | Backup of every movie baked to a device. |
| `settings.json` | Display unit, audio latency per output, last installation. |
| `scan-debug/<time>/` | Pictures and `stats.json` of a view, when **Save debug frames** is ticked. |

A `devices.json` that cannot be read is moved aside as `devices.json.bad`, never overwritten. A `presets.json` that
cannot be read is left as it is: the effect list says so and no preset can be saved until it is fixed or removed.

The display unit and packages are on the **Settings** screen (section 7).

## 3. Setup: New lights, Devices and Installations

### New lights (set-up wizard)

Walks new lights from the network to a checked scan, in the order the separate screens would be used. It uses the
same lists and files as those screens; everything it does can also be done there.

Where it opens: **New lights** in the navigation, **Set up new lights…** on Devices and on Installations, and by
itself on the first start.

The bar at the top shows the step; it cannot be clicked. One line under it says what to do, a red line why **Next**
did not go on.

1. **Lights**: searches the network once (**Search the network** searches again, **Stop search** ends it) and lists
   every known device with a tick, its name (can be changed), LEDs, color format, address and firmware. Devices
   that hang in no installation yet are ticked. **Add** takes an IP address. **Test colors** shows which string
   it is. **Next** connects every ticked device and stays if one does not answer or reports 0 LEDs. An orange
   firmware line is a note, not a stop.
2. **Installation**: **A new installation** (named after the first ticked device; change it) with its shape,
   **Tree (3D, walk around it)** and its height or **Wall (2D, one picture)** and its width, 0.1 to 50 m. Or **Add to an installation**: the
   lights go to its end, its shape stays as it is, and one that is scanned must be scanned again (the red line says
   so). **Next** saves the installation and makes it the one every screen works on.
3. **Speed** (optional): per ticked device its frame timing and **Test…**, the frame-rate test (see Devices) in
   place of the list. **Next** without testing skips it.
4. **Scan**: the Scan screen (section 4), set to the shape and size of step 2: camera, scan, missing LEDs.
   **Next** saves a scan that is not saved yet; without a scan it stays. **Scan later** (bottom bar, left of
   **Back**) ends the wizard without a scan: the installation is kept.
5. **Done**: what was set up (devices, LEDs, what the scan found, how many devices have a measured speed), and
   **Open Show**, **Scan screen**, **Set up more lights** (the wizard again from step 1).

**Back** and **Next** first stop what the step lit; the next step can be used when the lights are off (a step that
does not stop is waited for 5 s). Going back keeps what was done. Pressing Next again on an earlier step updates
what it wrote: the same installation, never a second one. There is no Back on step 1 and none on Done.

What is saved when:

- Devices: when they are found or added, as on the Devices screen.
- The installation: on **Next** of step 2.
- Frame timing: on the test's **Fit & save**.
- The scan: on **Find the missing LEDs** or **Done** in its step, or on **Next** of step 4. Captured views that are not saved are kept as on the Scan
  screen and offered again.
- LEDs that were found or placed afterwards: at once.

**Cancel** (bottom left) stops the step, ends the wizard and goes to Devices; the next visit starts at step 1.

- If this visit made a new installation, it asks: **Keep it** (it stays, not scanned or as far as it got, to finish
  later), **Delete it** (the installation and its views are removed) or **Continue setup** (go on with the wizard).
- Never undone by Cancel: the devices in the device list, frame timings, and the scan or corrections of an
  installation that was there before.

Leaving and coming back:

- Going to another screen in the navigation switches the lights off and keeps the wizard's place and entries
  until the app closes. Coming back continues on the same step.
- After a restart the wizard starts at step 1. If an installation has devices but no scan, had its devices
  changed, or has captured views that were not saved, step 1 shows **Unfinished** with a list and **Continue**.
  Continue ticks that installation's devices and goes straight to step 4 with it; nothing is written to the
  installation and its shape is not changed. Cancel then keeps it without asking. Nothing is picked beforehand: pick one first.
  **Not now** hides the picked one until the app is started again (for one that is meant to stay unscanned).
  Delete it on Installations to remove it for good.

Without a camera (a desktop without a webcam):

- Step 4 says "No camera here: press Scan later and scan on a phone." when the app has no camera support at all; a
  camera that is merely not found shows in the scan's own status after **Start camera**. Either way press **Scan later**.
- Then move the installation to a phone: on the desktop, Settings → Packages → **Export…**; on the phone,
  **Import…** with **Add the package's devices** ticked, then **New lights** → **Continue** and scan there.
  Export it on the phone and import it on the desktop: it arrives beside the unscanned one as "name (2)"
  (packages never overwrite); delete the unscanned one on Installations.
- **Demo (simulated lights and camera)** on step 4 runs the rest of the wizard without a camera or lights.

What lights the string in the wizard, and nothing else does:

| Step | Lights on |
| --- | --- |
| Lights | **Test colors**: red, green, blue, white, then off. |
| Speed | **Start** in the frame-rate test (it blinks and flashes; read its amber box). **Close (lights off)** ends it. |
| Scan | **Start camera** (all lights on, some flash), **Start scan** (flashing patterns), **Find the missing LEDs** (one at a time). Under **Advanced** also the buttons of the single steps. |
| Check | **Capture and check**, the slice switch. |

Opening the wizard and the network search light nothing. Every Back, Next, Cancel and Scan later, leaving the
screen and closing the app stop what was lit and switch it off. The wizard never uploads or deletes movies.

### Devices

The list of known controllers. **Set up new lights…** opens the wizard above.

- **Search the network** (about 3 s; **Stop search** ends it): new controllers are added; a known one that got a new address is updated and
  keeps its name and settings.
- **IP address** + **Add**: for networks where the search finds nothing.
- Select a device to rename it, change its address, or:
  - **Connect**: logs in again. Use it after the Twinkly phone app was open.
  - **Identify (blink)**: blinks the string white three times, then off.
  - **Test colors**: red, green, blue, then white (on RGBW strings the white LED), then off. Wrong colors mean the
    LED type is set wrong in the Twinkly app.
  - **Remove**: takes it off the list (installations that use it keep it until you untick it there).
- Once a device is connected its firmware version is shown. An orange line under it means LightShow does not know
  that firmware yet: frames or movies may not arrive. It is a note; nothing is blocked.
- **Uniform frames (strobe, flashes)**: output mode. Off (default) sends a frame in which all LEDs have the same
  color through the controller's faster solid-color path. Switch to **Always sent as frames** if strobes or flashes
  look uneven or delayed against the rest.

#### Frame-rate test

Measures how fast the controller really shows frames. Without it frames are sent without a limit ("Not measured").
The result limits live output and the frame rate of baked movies.

1. Select the device, **Frame-rate test…**, **Start**. This lights the string. The patterns blink; the last row
   flashes the whole string (the amber box says so). Use **Skip this row** if anyone nearby is sensitive to
   flashing light. The **?** beside the heading has the instructions in short.
2. Each row plays its pattern live, starting slowly. Raise the **frames per second** slider (1–60) until you see
   colored LEDs or a wrong pattern, then press **Issues start here**: the rate just below is recorded and the next
   row starts. If the row still looks right at 60, press **Still fine at 60**.
3. Rows: 5 %, 25 %, 50 %, 100 % of the LEDs changing per frame, then "Whole string flashes" (only in the default
   output mode).
4. **Fit & save** stores the result with the device; it is shown under **Frame timing**. It can be pressed before
   the last row: skipped rows keep their earlier values. **Close (lights off)** leaves the test at any time
   without changing anything.

How to judge:

- LED rows: the row's share of the LEDs, spread over the whole string, blinks white on and off; all other LEDs stay
  dark. **Issues** = any LED with a color (red, green, blue, a yellow tint), LEDs that stay lit or dark out of
  step, or blinking that stalls and jumps.
- Flash row: the whole string flashes white. **Issues** = colors, missed flashes, stutter.
- When unsure, press **Issues start here** early: a rate that is too low only costs smoothness, one that is too
  high shows broken frames. Move the slider down again to check where it turns clean. Look at the far end of the
  string too.
- If sending fails during the test it stops and saves nothing; press **Start** again.

### Installations

An installation is a named set of devices that hang together (the tree, the wall) with one scan and its device groups.

- The installation to work on elsewhere is picked in the **top bar**; this screen is where they are made.
- **New**, then type a name and tick the devices. The order of ticking is the order of the LEDs.
  **Set up new lights…** opens the wizard instead, which also scans.
- **Device groups**: **Add group**, name it, tick its members. Effects can be limited to a group (mask "DeviceGroup"),
  e.g. "inner string" and "outer string".
- **Duplicate** copies everything including positions. **Delete** removes the installation and its scan.
- **Scan** opens the Scan screen on the selected installation.
- The line under the name says **Not scanned**, **Scanned, N uncertain**, or **Devices changed, needs a rescan**.
  The last one appears when devices were ticked or unticked (or a device's LED count changed): LEDs of devices that
  stayed keep their positions, new ones have none, and the saved views no longer fit. Scan again from the start.

Every change here is saved at once.

## 4. Scan

The screen is one camera picture, in colour and as large as the window lets it be. The line below it says what to do
now, the highlighted button goes on. The mouse wheel (two fingers) zooms the picture, a drag moves it.

1. Pick the installation in the top bar. Before a first scan also what it is: **Tree (3D, walk around it)** with its
   height, or **Wall (2D, one picture)** with its width. Make the room dark.
2. **Start camera**: the camera comes on and all lights light, so that you can point it. The camera is only on until
   you are done, press **Stop camera** or leave the screen. The slider beside **Show scanned lights** makes the
   picture darker or brighter: the lights should be small separate dots.
3. **Start scan** (not yet scanned): the lights flash in patterns. Hold the camera still. A wall
   needs one scan. For a tree walk an eighth of the way around and press **Scan this side**, about 8 times; **Enough
   sides** goes on.
4. **Does every circle sit on a light?** Each scanned LED is drawn as a circle: green measured, orange uncertain, red
   not seen (a guess), blue placed by you. **Show scanned lights** switches them off and on. Click a circle that is
   wrong: its LED blinks, click where it really is. (A scan that is new must be saved first: go on once.)
5. **Find the missing LEDs** saves the scan and lights every missing LED alone. What the app sees it places itself. Someone
   may walk through the picture: an LED that is not clear at once is looked at up to 4 times.
   For each LED it cannot place it asks: the LED blinks, click it in the picture, or **Skip** it. **Back** goes to
   the one before, **Finish** ends it. The circles are hidden meanwhile.
6. When nothing is left everything is saved, and lights and camera go off. A tree LED clicked or found from one side
   only is orange: start the camera again on another side to measure it.

#### An installation that is scanned already

**Start camera** flashes a few known LEDs and works out where the camera stands, so the circles fit also after the
camera was moved. If that does not work, the app says why. Point the camera at the
lights, which are lit now, and press **Try again**; or line the circles up yourself: drag the circles onto the lights, the
mouse wheel (two fingers) makes them bigger or smaller, **Smaller**, **Larger**, **Turn left** and **Turn right** do
it in small steps. Then **They fit**. **Move the circles** starts the same by hand. For a tree this only works from about where a view was
scanned: circles that are moved in the picture do not turn around the tree.

- **Scan again** (wall): press it when many circles sit beside their lights, e.g. because the net was moved or the camera
  looks from another angle. Every LED the camera sees is measured anew. One it does not see goes along with its
  neighbours; if they moved it turns orange and **Find the missing LEDs** looks for it. LEDs placed by hand stay by
  hand unless they are seen close by. For a net that was hung up completely anew use **Start over**. **Add a side** (tree): one more view; all positions are then computed again, and LEDs placed by hand
  are lost (the app warns).
- **Start over**: a new scan from nothing. What is saved stays until the new scan is saved.
- **Undo** takes the last scan, search or click back.

**Advanced: single steps, 3D view, positions as numbers** (below the picture) shows the three steps this is made of,
with everything there is to set.

### Advanced

Three steps, picked with the buttons at the top: **1 Scan** (capture the lights with the camera),
**2 Fix** (fix single LEDs, fill gaps), **3 Check** (slice check, automatic check). The steps share the
installation from the top bar and its point cloud. Going to another step stops what the step before lit.
Fix and Check work on the same corrections: they are saved by **Save**, when you go back to step 1 and when
you leave the screen.

### Step 1: Scan

The lights show all-on, all-off and a series of blink patterns; the camera takes a picture of each and the app works
out which light is which LED. All devices of the installation are scanned together.

#### Before the first capture

The left column goes top to bottom in the order you use it.

1. Pick the installation in the top bar, and **What is scanned**:
   - **Wall (2D, one picture)**: one view, flat positions. Enter the **Wall width** (of the lit area).
   - **Tree (3D, walk around it)**: several views around the tree. Enter the **Tree height** (of the lit part).
   The result is scaled to that size, so measure it roughly right. A **view** is one place the camera took a
   picture from.
2. Make the room dark. Switch off other lights, screens and anything that blinks; cover windows and mirrors behind
   the lights if you can.
3. Pick the **Camera** and press **Start camera** to see its picture. **Stop camera** (shown while it is on) switches it
   off. The camera is only on while it is used: it goes off after the view of a wall, on **Save**, and when you leave
   the step. Between the views of a tree it stays on so that you can aim. Without **Start camera**, **Capture this
   view** switches it on for the capture only.
4. Exposure: leave **Fixed exposure** ticked and move the slider until the picture is nearly black and the lights
   are small separate dots. Left = darker. Too bright: the room is visible and neighbouring LEDs melt together.
   Too dark: dim LEDs vanish. This is the biggest lever (in a lit room automatic exposure found 152 of 400 LEDs,
   exposure -8 found 327). On Linux the slider is disabled; on Android it is exposure compensation, not a fixed value.
5. The line below the slider says what to do next. Then **Capture this view**.
6. **More settings** (folded; open it with its heading) holds what usually stays as it is: **Hold per pattern**
   400 ms, **Shorter: take pictures as soon as the lights change** on, **Pattern brightness** 0.5, **Demo
   (simulated lights and camera)** and **Save debug frames**. Each has a **?**.

**Demo (simulated lights and camera)** runs the whole flow without hardware and does not touch the real devices.

#### Capture

- **Capturing flashes the lights in fast patterns** (the amber box above the button says so). **Capture this view**
  takes one view: it runs the patterns twice (two passes, the second at double brightness) and
  merges them, because each pass loses different LEDs. The lights are off afterwards. **Stop capture** (shown only
  while a capture runs) stops it and switches the lights off.
- Below the button: the list of views ("View 1: 440 LEDs"), the ring, **Remove last view** and **Start over**, then
  **Compute positions** and **Save**. **Save** is the highlighted button while there are unsaved views. The right
  view shows the computed positions (and the camera positions of a tree scan).
- Hold the camera still during a view: lean it on something or use a tripod. A phone held by hand works, but a
  moving camera is the usual reason for a retake.

Wall: stand straight in front, everything in the picture, **Capture this view**, check, **Save**. Capturing again
replaces the view.

Tree:

1. View 1: 2–3 m away, the whole tree in the picture, camera upright.
2. Walk an eighth of the way around, same distance, same way of holding the camera, **Capture this view**. Repeat,
   about 8 views. Positions appear from the second view on.
3. The ring shows which sides have a view. When it is closed the guidance says so; add views facing LEDs that are
   still orange or red if you want.
4. **Save**.

After a view:

| Message | What to do |
| --- | --- |
| "The camera moved during this view, so it was not used" | Hold still, capture again from the same spot. |
| "View N could not be placed" / "does not fit the others" | **Remove last view**, take it again nearer to an earlier view. |
| "This picture is W x H, the earlier views are …" | The phone was turned. Hold it as before, or **Start over**. |
| "No LED could be identified" | Camera does not see the lights, or the picture is too bright: see Troubleshooting. |
| "Left out N LEDs seen away from their neighbours" | Reflections were dropped. Normal. |
| "The camera did not show N pattern changes" | Camera or controller lag: untick "as soon as the lights change" (under **More settings**) and raise the hold (try 700 ms). |

#### Saving, drafts, adding a view later

- Nothing changes in the installation before **Save**. **Unsaved views** is shown until then.
- Captured views are written to a draft file at once. If the app closes or you leave the installation, they are
  restored next time ("Restored N views…"): press **Compute positions**, then **Save**, or go on capturing.
- **Compute positions** solves again, e.g. after changing height or width. **Start over** forgets the views.
- To improve a tree scan later: pick the installation and go to step 1 (its saved views load by themselves),
  **Capture this view** from the side that needs it, **Save**.
- Saving a scan computes all positions again. Corrections made by hand on step 2 are lost; the step
  warns in orange when the installation has any ("N LEDs were placed by hand").

Colors in the view: green = measured, orange = uncertain, red = not seen (placed between its neighbours on
the string).

### Step 2: Fix

Fix what the scan got wrong. The 3D view: drag orbits, right or middle drag (two fingers) pans, wheel (pinch) zooms,
tap selects, double tap re-frames.

A **wall** installation (scanned as Wall) is shown flat wherever this view is (Scan, Show): you look straight at
the wall and a drag does not turn it. The view fits the whole wall when it is opened and when the window is
resized; wheel zooms and right or middle drag pans as usual. Dragging the selected LED moves it on the wall.

Status colors (the **?** beside the summary lists them): **green** measured, **orange** uncertain, **red**
not seen (placed between neighbours), **blue** by hand. The filter and the rows use the same words: Measured,
Uncertain, Not seen, By hand. A row reads like "Tree string, LED 41 · uncertain, 30 % sure".

1. The **LEDs** list starts filtered to **Needs a look** (uncertain and not seen).
2. Switch **On the real lights** on: the selected LED blinks on the string, so you can compare where it really is
   with where the view shows it.
3. Fix the selected LED:
   - **Drag** it in the 3D view (it moves in the screen plane; turn the view to move it in depth).
   - **X− X+ Y− Y+ Z− Z+** move it one **Step** along an axis (Y is up).
   - **Interpolate from neighbours** puts it on the line between the nearest good LEDs before and after it on its string.
   - **Mark as correct** keeps the position and stops flagging it.
   Any of these makes it blue (by hand).
   **Put strays between neighbours** (under the list) does the interpolation for every uncertain or unseen LED that
   lies far from its string neighbours, in one undo step. Those stay red: check them.
4. **Undo** takes back the last step. **Save** saves; going back to step 1, leaving the screen or changing installation saves too.

#### Filling gaps (the red LEDs)

Red means the scan never identified that LED: it was hidden, too dim, blurred into a neighbour, or its code was
misread and thrown out. Its position is only a guess between its neighbours. **Fill gaps** (under **LEDs the scan
did not see**) looks for each of them again, one at a time (**Stop filling** ends it):

1. Leave the camera where it sees the lights (a wall: where it stood for the scan is best) and keep it still.
2. Press **Fill gaps**. A few measured LEDs are flashed first to work out where the camera stands, then every red
   LED is lit alone at full brightness and looked for in the picture. With one LED lit there is no code to misread.
3. The status line says how many were placed and why the rest was left:

| Left because | Meaning |
| --- | --- |
| not seen | No light showed, not even a faint one: the LED is hidden from this camera position (or broken). A brighter picture (the exposure slider) can help. |
| not clear which light | Several lights came and went with the LED (the LED and a reflection), also when it was looked at again. |
| on another LED's light | Tree: the light is where a measured LED already is, or two gaps showed as the same light. On a wall strands may cross, so there the neighbours decide. |
| away from their neighbours | The light is far from the LED's string neighbours: a reflection of a hidden LED. |
| sightings do not agree | Tree: the line of sight from this pass misses the one from an earlier pass by more than 5 cm, so one of them was another light. Only the new one is kept: run a pass from another side. |

What is left stays red: run it again from another camera position, or place it by hand (click to place,
below). A pass takes about half a second per LED, a few seconds for one that is not clear.

- **Wall**: a found LED is measured (green) at once.
- **Tree**: one camera position gives only a direction. After the first pass the LED is orange (put at its
  neighbours' distance); move the camera a good way around the tree and press **Fill gaps** again: an LED seen from
  two sides becomes green. Needs a 3D scan and the same camera, held the same way.
- The camera is checked after every 10 LEDs. If it moved a little, those LEDs are measured again; if it moved far
  the pass stops ("The camera moved…") and keeps what it had. The same if the lights or the camera stop answering
  in the middle of a pass.
- The lights are switched off when a pass ends. If they do not answer, that is tried once more; if it fails again
  the status ends with "The lights may still be on": switch them off with Devices → Identify or `--off`.
- Everything one pass places is one **Undo** step and is saved like any correction.
- Saving a later scan on step 1 (also one with just a view added) computes all positions from the views again:
  gaps filled before are open again. Fill gaps last.

#### Click to place

For what Fill gaps leaves:

1. Point the camera at the lights and press **Find camera**. Known LEDs flash while the camera's place is worked
   out; then its picture appears beside the 3D view and the selected LED blinks.
2. Select a red LED (the first one is selected for you) and click it in the picture. Tick **Freeze the picture
   with the LED lit** if the blinking makes it hard to hit.
3. **Wall**: the click is its place; it turns blue (by hand) and the next red LED is selected.
   **Tree**: the first click is only noted. Move the camera to another side, **Find camera** again, select the LED
   and click it again: it is placed where the two lines of sight cross. Or press **Place roughly at the
   neighbours' distance** after one click: orange (uncertain).
   The clicks must agree: if the two lines of sight miss each other by more than 5 cm (one click was on another
   light or a reflection), nothing is placed, the status says "The clicks do not agree" and the earlier click is
   forgotten: click the LED again from another side. An LED that is placed but ends up far from its neighbours
   on the string stays selected with a warning: check it, **Undo** takes it back.
4. **Stop placing** closes the picture and switches the camera off. Leaving the step does the same.

- Keep the camera still between **Find camera** and the clicks; after moving it, press **Find camera** again.
  While the camera is being found, and if that fails, the picture is closed: no click is placed by where the
  camera stood before. **Fill gaps** and going to step 3 also end click to place; press **Find camera** again afterwards.
- The camera is the one used on step 1, or the one picked under **Automatic check** on step 3; the picture is
  kept dark (exposure -8) so that the lights stand out.

### Step 3: Check

Two ways to find misplaced LEDs you would not spot in the list. The **Selected LED** tools of step 2 (drag, the
axis buttons, Interpolate, Mark as correct) are here too, to fix what the check finds. Leaving the step ends the
slice and a running check (**Stop check** ends the check at once).

#### Slice check

Switch **Slice on** (and **On the real lights**): only the LEDs
that the scan puts inside a thin slab light up. Choose the **Axis** and **Thickness**, move the slider through the
installation and watch the real lights: they should form a clean band that moves steadily. A light that is on
well ahead of or behind the band is misplaced: tap it in the 3D view and fix it. Do it once per axis.
**Brightness on the lights** dims the band.

#### Automatic check (a check view)

Tree scans only (it needs the camera facts a 3D scan finds). Stand somewhere you did **not** scan from, same camera
held the same way as for the scan, lights in the picture, **Capture and check**. Every LED seen farther than
**Misplaced from** (pixels) from where the scan says it should appear is listed, worst first, and marked uncertain.
Pick one from the list to select it. It needs at least 8 known LEDs in the picture. "None looks misplaced" can also
mean the camera position could not be worked out; check from a second spot.

## 5. Show

One screen for everything a show is made of. A **show** holds **scenes**, **timelines** and **clip groups**. A scene is
a stack of **layers**; a timeline has **tracks** with **clips** on them; a layer or a clip is one effect with its
parameters. The show's name, **Save**, **New** and **Open** are in the top bar.

| Where | What |
| --- | --- |
| Left | **Effects** (the library, your presets first), **Scenes** and **Clip groups** (these two fold; folded at first). |
| Middle, top | The 3D view (flat for a wall) with the rings of the selected effect. |
| Middle, bottom | The timeline's bar, the **music strip**, the **transport** and the **lanes**. |
| Right | The properties of what is selected: the track, the clip and the effect, or the scene's layers. |

On a smaller window the side panels fold away. Below about 1000 px only **Effects** folds (its button is at the end
of the transport row); **Properties** stays beside the middle, narrower. Below about 760 px (a phone) both fold,
with the buttons **Effects** and **Properties**. **Close** in a panel shuts it again.

The screen edits either the **timeline** (the usual state) or one **scene**. Selecting a scene under **Scenes**
switches to it: a blue line "Editing scene '…'" appears above the timeline's bar, the right panel shows the scene's
layers, and ▶ plays the scene. **Back to the timeline** on that line returns. Switching stops what the other one
lit.

A third thing it can edit is a **designed effect** (green line "Editing effect '…' — every clip and layer that uses it changes."), see
[Designed effects](#designed-effects-my-effects).

### The show file, autosave and undo

- **Save** (top bar) saves under the name in the box; **Open** loads the one picked in the list beside it; **New**
  starts empty. With unsaved changes, **New**, **Open** and closing the window ask first (the question appears
  above the screen, with **Yes** and **No**), and so does saving under the name of another saved show. New and Open
  are disabled while a bake runs. Every change is also kept in an autosave: if the app closes without a save, the
  next start offers to restore it.
- **Undo** / **Redo** (top bar, Ctrl+Z / Ctrl+Y, up to 50 steps) take back any change to the show: scenes, layers
  (add, remove, order, on/off, blend, opacity, priority, white light), clips, tracks, groups, colors, palettes,
  parameters (keys, formulas, balls), masks and a ring dragged in the view. One slider drag or one turn of the
  wheel is one step: changes of the same value less than half a second apart count as one. There is one history
  for the open show, whether the timeline or a scene is being edited. **New** and **Open** clear it. A text box
  that has the focus keeps Ctrl+Z for its own text. What plays follows: the result shows in the next frame. The
  selection stays at the same place in the lists.

### Effects (left)

- Every effect, grouped by family (Math, Random, Shape, Classic, Music, Expression, Modifier), each with a
  one-line description and a small live demo. The demo plays the effect on a made-up sheet of LEDs bent into half
  a circle; music effects hear a steady made-up beat, and modifiers are shown working on a simple effect below
  them. Type in **Search effects** to narrow the list (name, family or description).
- **Click** an effect to see it on the lights: it plays alone, looping, on the real lights and in the view
  (whichever is ticked in the transport row), with its default settings; a preset plays with its saved settings, a
  modifier on a simple effect below it. The arrow keys move on to the next entry. It plays while the list has the
  focus (a playing timeline pauses for it): click anywhere else and it ends. What played before comes back (the
  scene, the layer preview, or the playhead's frame if the output was on), or the lights go off if nothing was
  playing. ▶, ■ and leaving the screen end it too. Without an installation the status line says so and nothing
  lights up.
- **Double-click** an effect to add it: on the timeline as a clip at the playhead on the selected track, 2 s long
  (**+ Clip** does the same with the picked effect); in a scene as a layer (**Add as layer** does the same).
- A clip that was just added shows at once, in the view and (with **On the real lights** ticked) on the lights; if
  the playhead stands outside the clip it goes to the clip's start.
- **Gravity** makes what is lit below it fall. Put it on a track above, for example above a ball: from the start of
  the Gravity clip the ball drops as one piece, bounces and comes to rest on the lowest LEDs. It falls anew when all
  was dark in between. **Threshold** keeps a dim background in place. **Drip** leaves the ball where it is and sheds
  falling sparks from it (it was called Gravity before; clips made then are now titled Drip).
- **Drag** an effect onto a track to make a clip where you drop it, 4 s long (start and end snap to beats if
  snapping is on).
- **Presets**: below the list. Select a layer or a clip, type a name, press **Save as preset**: its effect is
  saved with all its settings (palette, color, parameters, keys, music links, expressions). Presets are listed
  first, under **My presets**, for every show, with a live demo. Use them like any effect. Each use is a copy;
  changing it does not change the preset. Saving under a name that is taken updates that preset (picking a preset
  fills in its name). **Delete preset** removes the selected preset after a second press; layers and clips made from it
  stay. Blend, opacity and masks belong to the layer or track and are not part of a preset. A group copy cannot be
  a preset.

### Scenes (left)

- **Add scene** makes one and edits it. Select a scene to edit it; type in the box under the list to rename it;
  **Remove** deletes it.
- Selecting a scene lights nothing. ▶ plays the whole scene until ❚❚ or ■; while it plays, selecting another
  scene plays that one. |◀ and the frame steps are for the timeline and are disabled here.
- **Layers (bottom first)** (right panel): the tick box switches a layer off without removing it. **Up** /
  **Down** reorder, **Remove** deletes.
- **Preview** shows the selected layer alone for the number of seconds beside **Loop**: looping until **Stop
  preview** if Loop is ticked, once per press if not. If the scene was playing it continues afterwards.
  **Preview a clip group** (shown when the show has groups) previews the picked group for its own length.
- **Place at playhead** puts the scene onto the timeline at the playhead, 4 s long, each switched-on layer as a
  clip on a new track, and shows the timeline. The clips are copies; later changes to the scene do not reach them.
- Music-bound parameters get no music in a scene: playing a scene and Preview treat the music as silent, so such a
  parameter sits at its "silent" value. Hear them on the timeline.

### The timeline's bar

The timeline picker (**+** adds another timeline), **Length** in seconds (it grows when a clip is put past the
end), **+ Clip**, **− Clip** (removes the selected clips, like the **Delete** key), **+ Track**, **− Track** (removes the selected track
with its clips).

### Music strip and the Music… flyout

The strip above the transport shows the song's name and its waveform with the beats; click the waveform to move
the playhead. **Music…** at its right opens a flyout with everything else about the music:

- **Choose music…** picks the timeline's song and analyses it (beats, tempo, bass/mid/treble). Waveform and beats
  appear behind the lanes and the timeline grows to the song's length. The analysis is kept in the workspace, so
  the same file loads at once next time. **No music** removes it.
- **Add beat and spectrum tracks** adds two tracks over the whole length: the spectrum by height and a pulse on
  every beat. They are ordinary tracks; change or remove them like any other.
- **Volume** (0–100 %): how loud the music plays, also for the calibration beeps. It is remembered and changes
  only what you hear: analysis, beats and what the lights do stay the same.
- The meters **Bass**, **Mid**, **Treble**, **Level**, **Beat** show live what effects get as music input.
- **Latency calibration**, see below.

**File types**: mp3, wav, flac, ogg, and AAC as **m4a, aac, mp4** (of an mp4 video, the sound). AAC files are
converted once ("Converting…", **Stop loading** stops it) and kept as `<hash>.wav` in the workspace's `cache/decoded` folder, about
10 MB per minute; delete those files to free space, they are made again when needed. The show keeps pointing to
your original file. The conversion uses Windows' own decoder (N editions: install the Media Feature Pack),
Android's own decoder, and on **Linux the `ffmpeg` program**: install it (e.g. `sudo apt install ffmpeg`) or the
app says it was not found. Copy-protected files (old iTunes purchases, .m4p) cannot be read.
A file is read up to **3 hours or 2 GB of decoded sound**; a longer one is refused as "too long" (on Linux a
file over 3 hours is cut there): cut it shorter first.

There is no separate Music screen any more, and a song cannot be played without a timeline. To play a song with
lights: **Choose music…** on a timeline, add clips (or **Add beat and spectrum tracks**, which is the former
built-in show), tick **On the real lights** and press ▶.

#### Latency calibration

Sound reaches your ears later than the player thinks (Bluetooth: a lot). Calibrate once per audio output.

1. Pick the installation in the top bar, open **Music…**, press **Start calibration**. What was playing stops.
2. The speakers play a high and a low beep in turn, half a second apart; the lights go on with the high beep and off
   with the low one.
3. Move the slider (−500..500 ms) until on/off and the beeps agree. Positive = lights later. No beeps? The
   status says so when the music **Volume** is at 0 %. Pressing ▶, a preview or a click in the effect list ends the calibration.
4. **Save for this output**.

The value is kept per audio output and switches by itself when the output changes. An output that was never
calibrated uses the value calibrated last, and the flyout says so.

### Transport

The row directly above the lanes.

| Control | What it does |
| --- | --- |
| **\|◀** | Playhead to the start. |
| **◀\|** | One frame back. |
| **▶ / ❚❚** | Play from the playhead, or pause. In a scene: play the scene, or stop it. |
| **\|▶** | One frame forward. |
| **■** | Stop: lights off (also ends a preview and the calibration). |
| `0:06.24 / 0:10.00` | The playhead and the length as minutes:seconds.hundredths, and beside it the **frame** number. |
| **Snap to beats** | Clip starts and ends, and the tilt wheel, go to the nearest beat. Without music nothing snaps. |
| **Loop selection** | ▶ repeats only the marked stretch (see Lanes). |
| **On the real lights**, **3D** | Where it plays: on the string, in the view above. From the next start. |
| **fps** | Frames per second (1–60 are used), from the next start. |
| **?** | The lanes' mouse actions and the keys below. |

- **A frame** is 1 / fps seconds. A frame step pauses playback and moves the playhead by exactly one frame, never
  before the start or past the end.
- While paused the view and the lights show the playhead's frame, and follow it when the playhead or anything in the
  selected clip changes. Moving the playhead, adding a clip or changing one switches the lights on by itself if
  **On the real lights** is ticked; ■ or leaving the screen switches them off. If the lights do not answer, only ▶
  tries them again. Playback stops at the end (or starts over at the start of the loop selection).

Keys, while the lanes or the transport have the focus (click the lanes first). Inside a text box they belong to
the text box.

| Key | What it does |
| --- | --- |
| **Space** | Play or pause. |
| **Left** / **Right** | One frame back / forward (pauses). |
| **Shift+Left** / **Shift+Right** | One beat back / forward if the music has beats, else 1 s. Does not pause. |
| **Arrow keys** with clips selected | Move the clips instead of the playhead: **Left** / **Right** one frame, with **Shift** one beat (1 s without beats), **Up** / **Down** one track. Click an empty track to select nothing; then the arrows move the playhead again. |
| **Delete** | Removes the selected clips, also inside a clip group. |
| **Esc** | Clears the loop selection. |
| **Ctrl+Z** / **Ctrl+Y** | Undo / redo. |

### Lanes

- The top band moves the playhead. Drag a clip to move it (also to another track), drag its edges to resize.
  Ctrl+click selects several; dragging one of them moves them all by the same amount. When one of them is at the
  start, at the end of the clip group you are editing or on the outermost track, none goes further (a timeline
  grows at its end instead). Wheel scrolls, Ctrl+wheel zooms. The **tilt wheel** (the second wheel, or tilting the
  wheel sideways) moves the playhead: right is forwards, left is back, one beat per notch if the timeline has music
  and **Snap to beats** is on, else 0.25 s per notch. Which way counts as right follows the system's scroll
  settings; a trackpad's sideways swipe does the same, one step per full notch of travel.
- **Loop selection**: drag with the **right** mouse button across the lanes to mark a stretch (shaded; it snaps to
  beats like clips do). While **Loop selection** is ticked, ▶ repeats only that stretch, on the lights, in the
  view and in the music; its range is shown beside the box. A right click without dragging, or **Esc**, clears it.
  If the music cannot start again at the loop's start (the sound device went away), the loop stops and says why.
  The selection is not part of the show: it is not saved and not undone.

### Designed effects (My effects)

A designed effect is an effect of your own: a stack of layers (effects and modifiers) plus **parameters** you
define. It is listed in the effect list under **My effects**, first of all, and used like any effect. Every use is
**linked**: change the design and every clip and layer made from it follows. It is saved in the show (and travels
with it in a package); other shows do not have it.

Making one (buttons under the effect list and under the scenes):

- **New effect** starts an empty one.
- **Save as effect** under the effect list, with one of **My presets** picked, makes one from that preset;
  **Save as effect** under **Scenes** makes one from the scene being edited (all its layers).
- **Edit effect…**, with one of **My effects** picked, opens that one again. So does **Edit effect…** on a use.

**The designer** takes the place of the timeline: a green line says which effect is edited ("Editing effect '…'"), with **Done** (back to
the timeline) and **Delete effect…** (opens a note and the button **Delete the effect**, which deletes it from the
show; the button is off while clips or layers use the effect). Opening it
lights nothing; ▶ and **Preview** loop the whole effect with the defaults of its parameters; **Done**, another
scene or another screen switch the lights off.

- Top line: the effect's **name** (two effects cannot have the same one) and its **description**, shown in the
  effect list.
- **Layers (bottom first)** and the properties of the selected layer are in the right panel, exactly as for a
  scene: there are no lanes here. **Double-click** an effect in the list on the left, drag it onto the layers or the
  view, or press **Add as layer** to add it. For a piece of timeline to reuse, make a **clip group** instead. Group copies and other designed effects cannot go inside one.
- **Parameters**: a heading row (**Name in formulas**, **Type**, **Label**, **Description**) sits above them.
  **+ Number**, **+ Color**, **+ Palette** add one (at most 64); **✕** removes it. Each has a
  **name** (letters and digits, starting with a letter; it is what formulas use, so names the formula language
  already has, like `t` or `sin`, are refused), a **Label** (what the uses show; empty shows the name), a
  **Description** (the **?** on the uses, and the text beside the name in the formula boxes' list) and a default.
  A number also has **Min**, **Max**, **Step** and a **Unit**. A parameter without a label shows its name written
  out (radius as Radius, innerRadius as Inner radius).

**Using the parameters inside the effect**:

- A **number** is a name in any formula of the layers: the channels of an Expression layer, and every parameter
  switched to **Formula**. With a parameter `speed`: `frac(h - t * speed)`.
- A **color** is three names, `tint.r`, `tint.g`, `tint.b` (each 0..1).
- A **palette** is picked in a layer's **Palette** field, listed first as "parameter: _name_".
- Renaming a parameter rewrites the formulas, palette fields, the values of every use and what groups expose
  of it in one undo step.
  Removing one, or changing its type, rewrites nothing: formulas that read it show the name in red and count it
  as 0.

**A use** (a clip or a layer of a designed effect) shows one section, **Parameters**, with what the design
defines and nothing of what is inside it: numbers with the usual mode switch (fixed, keys, music, formula) and
their range, colors with a swatch and `#RRGGBB`, palettes as a list. A value is the design's default until you
set it. **Edit effect…** opens the designer. A use whose design is not in the show (a file edited by hand)
draws nothing; the panel is titled **Missing effect** and a red line at the top says so.

A designed effect cannot be saved as a preset (it lives in its show). In a group, a number parameter of a use can
be made adjustable on copies like any parameter.

### Clip groups and linked copies (left)

A clip group is a piece of timeline to reuse. Every copy follows it. (A **device group**, made on Installations,
is something else: a set of lights.)

1. Select clips (Ctrl+click), **Group selected clips**. They are replaced by one copy of the new clip group. Rename
   the selected one in the box (**Clip group name**) under the list.
2. **Place a copy at playhead** puts another copy at the playhead on the selected track.
3. **Edit clip group**, or a double-click on a copy in the lanes or on the group in the list, opens the group's content in the lanes (purple line above the timeline's bar); changes there
   change every copy. **Back to the timeline** returns.
4. While editing a group: select a clip, pick a parameter under **Adjustable on copies**, **Make adjustable**.
5. Back on the timeline, select a copy: tick a parameter under **Own values** to give this copy its own value
   (fixed, keys or music); unticked, it follows the group. **Remove these values** drops them again.
6. A copy **longer or shorter than the group**: **Stretch** plays slower or faster to fill it (what a new
   copy does), **Loop** starts over, **Crop** goes dark.
7. **Make independent** gives the selected copy a group of its own ("… copy"); editing either no longer changes the other.

A clip group cannot contain itself, and clips inside a group are kept within its length.

### Properties (right)

On the timeline, top to bottom: **Track** (its **Name**), **Blend and look** (of the track), **Masks**, **Clip**
(**Start**, **Length**, **Fade in**, **Fade out**, in seconds), then the effect with its own title and sections.
In a scene: the layers list, then the selected layer's effect.

The effect's properties are in **sections** that fold: click a heading to close or open it. Which ones are open is
remembered per section until the app closes.

| Section | Content |
| --- | --- |
| **Layer**, or **Blend and look** | Blend, priority, opacity, white light. On the timeline these belong to the **track** and apply to all its clips. |
| **Color** | Color (sliders or `#RRGGBB`, with a swatch of the color as it is now) and the **Palette**, each palette with its colors as a strip: the show's own palettes first, then the built-in ones. For effects that have them. |
| **Effect** | The effect's parameters; **Unit** (m or % of installation); **Shell only** (Sphere); **Moves along** (axis). |
| **Ball 1**, **Ball 2**, … | One section per ball of Balls. |
| **Position** | The center (`x`, `y`, `z`) of effects with a place. |
| **Expression** | The formulas of the Expression effect: **Base**, then **Red**, **Green**, **Blue** (or **Hue**, **Saturation**, **Brightness**), mode **RGB** or **HSV**. |
| **Masks** | Where the layer or track shows. |

- **Blend**: **Replace** covers what is below it, **Add** adds its light to it. **Opacity** fades it.
- **Priority**: higher draws on top; equal priorities go by order.
- **White light instead of colors**: every LED keeps the brightness the effect gives it but loses its color.
  Strings with white LEDs (RGBW, AWW) then light those; plain RGB strings mix an even white. Brightness is that
  of the brightest color channel, so a full red or blue becomes a full white.

#### A parameter

One row: the name with its **?**, the value box with its unit, and the **mode switch**; the slider is below.

| Mode | Symbol | The value is |
| --- | --- | --- |
| **Fixed** | = | One number: slider and box (the box takes values outside the slider's range; the slider then grows to reach them). |
| **Keys** | ◆ | Keyframes. The **curve** shows how the value changes from the start to the end of the clip (lowest key at the bottom, highest at the top), with the keys as diamonds on it. **Drag** a key to move it in time, click an **empty place** to add one there (it starts with the value there is at that moment). **▾** beside it opens the keys' fields, **▴** puts them away: each key's time ("at N %"), its value with its unit and **✕** to remove it; between two keys, after **then**, how the value gets from one to the next: **Hard cut** (stays, then jumps), **Linear**, **Ease in** (starts slowly), **Ease out** (ends slowly) or **Ease in-out**. **Add key** adds one at the end, or between the last two. On a clip the times are percent of its length: resize the clip and the keys stretch with it. In a scene or in an effect of your own, which have no length, they are seconds. |
| **Music** | ♫ | An input (Bass, Mid, Treble, Level, BeatPulse) mapped from the value at **Silent** to the value at **Full**. |
| **Formula** | f(x) | One formula using `t` (seconds since the layer or clip started) and `bass mid treble level beat`, with the functions listed under Expression below, e.g. `0.5 + 0.3 * sin(t)`. Switching from Fixed starts with the fixed value as the formula. A broken formula is kept, says what is wrong in red and gives 0. The unit beside the box says what the result is counted in: for positions and sizes it is the value as it is saved, not as it is shown: 0 to 1 across the installation (0.5 is the middle), or meters if the effect is saved in meters. |

#### What a modifier changes

A modifier (Trail, Gravity, Drip, …) changes everything below it. On a clip, untick **Applies to everything below
it** to tick the tracks it changes, wherever they are; the other tracks stay as they are. The result is drawn where
the topmost ticked track is. With no track ticked it does nothing. When several modifiers share a track, they work
one after the other on all the tracks of both.

#### Typing a formula

Every box that takes a formula (a parameter in **Formula** mode, the base and the channels of **Expression**, the
own values of a group copy) colors what you type and offers the names you can use.

- **Colors**: numbers and `pi` orange, position and time variables (`x`, `h`, `t`, …) blue, music inputs purple,
  functions green, a designed effect's parameters pink; operators and brackets keep the text color. A name the
  formula cannot use there, and the place the formula breaks at, are **red and underlined**; the line below the box
  says what is wrong. The colors follow the light or dark theme.
- List of names: while you type a name, the names that start with it open under the box, each with what it
  is: `clamp(x, lo, hi)  x kept between lo and hi`. **↑ ↓** pick, **Enter** or **Tab** (or a tap) puts the name
  in, a function with its opening bracket; **Esc** closes the list. Typing on narrows it.
- **Ctrl+Space** (or **Alt+↓**) lists every name the box knows, with the one that fits the word at the caret picked. A parameter
  formula knows `t`, the music inputs, the functions and `pi`; an Expression box also knows the per-LED variables;
  inside the designer both list the effect's parameters first.
- While the list is closed, every key does what it does in any text box. While it is open, the keys above belong
  to the list: Enter takes the name and does nothing else. Only when the name is fully typed already (`t`, with
  `tan` and `treble` still listed) Enter closes the list and is the usual Enter.

#### Effects with more to say

- **Sphere**: center and radius have a **Unit**, m or % of installation. Percent carries over to other installations;
  meters stay the same size in the room. **Shell only** lights just the surface, as thick as the softness.
- **Balls** (family Shape): one or more balls of light (up to 64). Each ball has its own section, **Ball 1**, **Ball 2**, …,
  with a color (sliders or `#RRGGBB`) and the parameters `x`, `y`, `z` (center), `radius`, `inner` (radius of a hole
  in the middle, 0 = solid), `softness` and `brightness`. Every one of them can be fixed, keys, music or
  a formula, so a ball can move, grow and pulse. **Add ball** adds one a little beside the last; **Remove ball**
  removes that ball (one always stays). **Unit** works as for Sphere. Where balls overlap,
  the brightest wins per color channel.
- **Sphere Pulse**, **Ripples**, **Beat Burst**: the center is the parameters `x`, `y`, `z` (section **Position**), shown in the unit from
  Settings like a sphere's and saved in percent. Like any parameter they can be keyframed or follow the music or a
  formula, so the center can move. Older shows keep their center.
- **Expression**: three formulas (RGB or HSV) using `x y z` (0..1), `r`, `a` (angle), `h` (height), `i` (LED number),
  `t` (seconds), `bass mid treble level beat`. A broken formula is shown in red and renders as 0.
  Functions: `sin cos tan abs min max pow sqrt floor frac clamp(x,lo,hi) mix(a,b,t) noise(x,y,z) step(edge,x)
  smoothstep(e0,e1,x)`, and `atan2(y,x)` (the angle of the point (x, y), −π..π) and `hypot(x,y)` (its distance
  from 0). `r` and `a` are measured around the vertical axis, which suits a tree; on a flat wall build your own
  from the wall's middle: `hypot(x-0.5, y-0.5)` is the distance from it (rings: `frac(hypot(x-0.5, y-0.5)*4 - t)`)
  and `atan2(y-0.5, x-0.5)` the angle around it (a spiral: `frac(atan2(y-0.5, x-0.5)/(2*pi) + hypot(x-0.5, y-0.5)*3 - t)`).
  The optional **Base** formula (the box above the three channels) is worked out first for every LED; the channels
  read its value as `b`. That gives all channels the same pattern (`b`, `b`, `b`) or a shifted one
  (`b`, `frac(b + 0.33)`, `frac(b + 0.66)`) without writing it three times. Without a base, `b` is 0.

#### Masks

A mask limits where a layer or a track shows. **Add mask** after picking a kind; with several masks an LED must
pass all of them.

| Kind | Selects |
| --- | --- |
| Slice, Box, Sphere | A region in space, saved in percent or meters. A Sphere mask in percent is stretched like the installation; use meters for a round one. |
| HeightBand, AngleSector | A band of height; a sector of the angle around the vertical axis. |
| ChainRange | A range of LED numbers along a device's string. |
| DeviceSet | The ticked devices. |
| DeviceGroup | A device group of the installation (made on the Installations screen). |
| Capability | Devices with real white LEDs and/or devices with full color. |

Device masks refer to devices and groups by identity. A show opened on an installation that lacks them says so in
red at the top; those layers light nothing there.

#### Units

Positions and sizes are shown in the unit chosen under **Settings**. Changing the **Unit** of a sphere, balls or a mask keeps
it where it is and only changes what is stored (a formula is not a number: it stays as written). Before an installation is scanned nothing can be converted and
numbers are shown as stored.

### Placing an effect on the view

Effects with a place show it in the view as a ring with a label: the **Center** of Sphere Pulse, Ripples, Beat Burst
and Sphere, and one ring per ball of Balls (**Ball 1**, **Ball 2**, …, in the ball's color). Select the layer or
clip, then drag a ring. The view has rings once the installation is scanned.

A ball and a Sphere also have a circle in their real size (a second one for the hole). On a wall it is where the ball
cuts the wall; a ball too far in front of the wall has none. LEDs that the selected clip or layer can reach but that
are dark right now are blue: those inside the ball, and inside the masks if there are any.

**Masks** of the selected layer or track are drawn as blue outlines: slices, height bands, boxes, spheres and angle
sectors. With several masks an LED must be inside all of them. On a wall you see where a mask cuts the wall; an angle
sector and a slice through the depth have no outline there, and masks by device or chain only color their LEDs.

- In the 3D view the ring moves in the screen plane, at its own depth; turn the view to move it in depth. A drag
  that starts on a ring does not turn the view.
- On a wall the ring moves on the wall (x and y). With a single ring, a click anywhere on the wall puts it there.
- The x, y and z parameters follow as you drag. A fixed number just changes. Keys in a scene: the key at the start
  of the effect (0 s) is set, or added if there is none. Keys on the timeline: the key at the playhead (counted
  from the clip's start) is changed, or one is added there, so: move the playhead, drag, move the playhead, drag,
  and the effect travels between those places. With the playhead before or after the clip the clip's start or end
  is set.
- A coordinate that follows a formula or the music is not changed; the status line says so. The other coordinates
  still move.
- One drag is one **Undo** step. Dragging a ring pauses playback (the ring would otherwise run away with the
  playhead); press ▶ to go on.

## 6. Output: Bake and Backup

### Bake

Stores a scene or a stretch of a timeline of the **open show** on the controllers as a movie. It then plays
without the app, in a loop, without music.

1. Pick the installation and the show in the top bar. The show is baked as it is open, unsaved changes included
   (the status line says so).
2. Pick the **Scene or timeline**.
3. **From** / **To** in seconds. For a scene, To is how long it runs before it loops.
4. **Frames per second** (1 to 60) is the most you want: the movie uses the lowest of this, what each device plays, and what
   the frame-rate test measured for a full-change frame. Fewer frames per second = longer movie in the same room.
5. **Movie name** (up to 32 characters).
6. **Check room on the devices** says whether it fits. The app keeps a reserve on top of the movie's own frames
   (a tenth, at least 6 frames) because devices use some. If it does not fit: shorter or slower.
7. **Bake and play** (the highlighted button; **Stop baking** ends it while it runs): renders, saves a backup, uploads to every device, then starts the movie on all of them.

Things to know:

- Baking stops the live output.
- **The backup is written before each upload.** If the backup cannot be written, that movie is not uploaded.
- If it is cancelled or a device refuses, devices that already got the movie keep it and none is started.
- **Devices loop independently.** With several controllers each plays its own copy; they are not synchronized and
  drift apart over time. Bake things that do not need to line up across strings, or use one controller.
- LightShow never deletes movies by itself. **Clear all movies on the devices…** (its own row below) is the only way to make room, and
  the devices can only delete **all** movies at once, including those made in the Twinkly app, which are not backed
  up and cannot be brought back. It opens an amber warning with the button that does it: nothing is deleted before that second press.

### Backup

Every movie baked on the Bake screen is saved under `backup/` in the workspace before it is uploaded, and listed
on the **Backup** screen: that is the backup, nothing needs to be pressed for it. **Copy movies from the devices**
(for the installation in the top bar) copies what the devices hand out; Twinkly firmware known so far does not
give stored movies back, so the result line reads "not downloadable" for movies from other apps. Bake and Backup
share the connection to the devices: one job at a time, **Stop copying** ends it.

## 7. Settings

- **Coordinates shown in**: **Meters** or **Percent of the installation** (two radio buttons; of its bounding box). It changes how numbers
  are shown and entered everywhere; stored values keep their own unit.
- **Workspace folder**: where everything is saved (section 2).

### Packages

A `.lightshow` file (a zip) carries a project to another computer or the phone.

- **Export**: tick installations and shows, **Export…**. Included: the ticked installations (positions,
  groups, their devices with addresses, and the camera views of their saved scan, so a view can be added where the
  package arrives), the ticked shows, the music analysis. **Include music files** adds the music files from the
  workspace's music folder. Not included: the device list, settings, movie backup, unsaved scan views.
- **Import**: **Import…**. Nothing is overwritten: what clashes comes in as "name (2)", what is already
  there unchanged is left alone. The report lists everything. If anything in the package is wrong, nothing is imported.
- **Add the package's devices** also puts the installations' devices, with the addresses written in the
  package, into your device list on import. Leave it off for a package from someone else's network.
- A show's music path is only kept if the music file came in the package. Otherwise the report says to pick the
  music again (Show, **Music…**, **Choose music…**).

Typical use: scan and edit on the desktop, export with music, copy the file to the phone, import there.

## 8. Troubleshooting

| Symptom | Fix |
| --- | --- |
| Camera stops delivering ("The camera is not delivering frames", black preview) | Unplug the webcam and plug it in again, or pick another camera, then **Start camera**. `--cameras` shows a stuck one with 0 formats. Close other programs that use it. |
| Lights stay on (crash, killed process, cancelled CLI scan) | `dotnet run --project src/LightShow.App.Desktop -- --off <ip>`, or Devices → Identify (it ends with off). |
| Output stops or "Not reachable" after using the Twinkly phone app | The phone app took over the controller's session (one login at a time). Close it, then **Connect** on the Devices screen or start playing again. Do not keep both open. |
| No camera on this computer | New lights: **Scan later** on step 4, then scan on a phone and bring the installation back with a package (section 3, "Without a camera"). |
| Device not found by the search | Add it by IP. Check the phone or PC is on the same network; guest Wi-Fi often blocks it. |
| "'X' reports N LEDs, the installation expects M" | The string was changed in the Twinkly app. Press Connect on the Devices screen (it reads the new count), open Installations (the installation then says "needs a rescan") and scan again. |
| Scan identifies few LEDs | In this order: darker room; exposure further left; lower **Pattern brightness** (LEDs blooming into each other); untick "as soon as the lights change" (**More settings**) and raise **Hold** to 700 ms (lag); move closer; make sure nothing reflects the lights (window, floor). |
| Still low | Open **More settings**, tick **Save debug frames**, capture, and look at `scan-debug/<time>/` in the workspace: the pictures show at once whether they are too bright, too dark or blurred, and `stats.json` says how many blobs were dropped by which guard. `--decode <folder> <led count>` runs the decoder on it again. |
| Every tree view ends as "camera moved" | Use a tripod or lean the camera on something. With a shaky hand-held phone, untick "as soon as the lights change" (**More settings**). |
| Strobe or flashes out of step with the rest | Devices → **Always sent as frames**. |
| Stutter, broken colors at high frame rates | Run the frame-rate test; lower **fps** in the Show transport. |
| "m4a, aac and mp4 files need the program 'ffmpeg'" (Linux) | Install ffmpeg, or use an mp3, wav or flac file. |
| "Windows could not decode the file" | The file is copy-protected or not AAC; on Windows N install the Media Feature Pack. |
| Lights and music out of step | Show, **Music…**, Latency calibration, for the audio output in use. |
| "The music … is not there any more" / "is on another computer and is not opened" | Pick the file again: Show, **Music…**, **Choose music…**. |
| Bake: "has room for only N" | Shorter stretch, fewer frames per second, or Clear all movies (read the warning). |
| A red line at the top of the app at start | A workspace file could not be read; the line names it. |
| Space or the arrow keys do nothing on Show | The focus is in a text box, or outside the lanes: click the lanes. |
| The lights stay dark when stepping frames | Tick **On the real lights**. If the lights did not answer before, press ▶ once: only that tries them again. |

## 9. Known limits

- **Audio is unverified without speakers**: music playback, play-in-step and the latency calibration were built
  and tested without listening to them. Expect to calibrate, and report what is off.
- **AWW channel order is unconfirmed**: for amber/warm/cold strings the byte order (amber, warm, cold) and the color
  mapping are guesses. If colors look swapped on the AWW string, that is the place (`ColorEncoder.AwwOrder`).
- **Android has not been run on a device.** Build and packaging work; camera, permissions, audio output naming and
  the file picker are untested. On a narrow window the Show screen folds the Effects and Properties panels away
  behind two buttons (basic); the steps of Scan stack in one column that scrolls as a page.
- **Music-bound parameters are silent in a scene**: playing a scene and Preview (and group previews) render
  without music.
- A song cannot be played without a timeline (the former Music screen could).
- Fixed exposure: Windows only. Linux has no exposure control; Android offers exposure compensation.
- Several controllers baked with the same movie drift apart (no device sync).
- Only Twinkly devices.
- The `--scan` command does wall scans only; tree scans need the app.
- The workspace folder can only be changed with `LIGHTSHOW_WORKSPACE`.
- What Fill gaps places is lost when a later scan is saved (it is not part
  of the views). On a tree a light is also refused when any placed LED, even one on the far side, projects within
  2 pixels of it.
- The automatic check cannot tell "all fine" from "camera position not found".
- An adjustable parameter of a group cannot be renamed; remove it and make it adjustable again.

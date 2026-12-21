# LightShow quick start: 2D scan and effect test (Windows desktop)

## Run

```
dotnet run --project src/LightShow.App.Desktop
```

Needs the .NET 10 SDK. Data is saved in `Documents\LightShow` (set `LIGHTSHOW_WORKSPACE` to use another folder).
Starting the app never lights anything; lights only come on with **Scan** or **Play**.

## 1. Scan the string (wall mode, one camera position)

1. Aim the webcam so all lights are in the picture. Fix the camera; a darker room works better.
2. Open **Scan**.
3. Under "New installation from a device" type the controller's IP (RGB string: `192.168.178.52`, AWW: `192.168.178.63`)
   and press **Add device** (or **Discover** first). This asks the device for its LED count and creates an installation;
   it does not light it. Skip this step if the installation is already in the list.
4. Pick the camera and press **Start camera**; check the preview. **Fixed exposure** is on by default: the picture
   should be dark, with the lights as small bright dots. Move the slider left if the room is still clearly visible
   while the lights are on, right if the lights are barely visible.
5. Enter the width of the lit area in meters.
6. Press **Scan**. The string shows all-on, all-off and about 14 blink patterns (roughly 20 s), then switches off.
   **Cancel** stops and switches off.
7. The status line reports how many LEDs were identified; the plot shows green = measured, orange = uncertain,
   red = not seen (placed between its measured neighbours). The result is saved to the installation.

If few LEDs are identified: darken the exposure (the biggest lever: in a lit room automatic exposure found 152 of
400 LEDs, exposure -8 found 327), lower **Pattern brightness** (LEDs blooming into each other), raise
**Hold per pattern** and switch off **take pictures as soon as the lights change** (camera or controller lag, try
700 ms), move the camera closer.

**Save debug frames** writes every captured picture (PNG) and the decoder's statistics (`stats.json`: blobs found, how
many were dropped by which guard) to `scan-debug\<time>` in the workspace.

The same scan without the window (prints the result):

```
dotnet run --project src/LightShow.App.Desktop -- --scan 192.168.178.52 [width m] [hold ms, 400+] [brightness 0..1] [camera index] [exposure|auto] [--dump <folder>]
dotnet run --project src/LightShow.App.Desktop -- --decode <dump folder> <led count>
dotnet run --project src/LightShow.App.Desktop -- --cameras
dotnet run --project src/LightShow.App.Desktop -- --off 192.168.178.52
```

Defaults: 1.0 m, `400+` (hold 400 ms for the two reference pictures, then each picture as soon as the camera shows
the change; a plain number holds that long for every picture), 0.5, camera 0, exposure -8. A scan runs the patterns
twice, the second time at double brightness, and puts both together. `--cameras` lists the cameras (one with 0
formats is busy or stuck), `--off` switches a device off. `--dump` saves the frames and statistics; `--decode` runs the
decoder again on such a folder without lighting anything.

## 2. Test effects on the lights

1. Open **Effects** and pick the installation.
2. Pick an effect; its numeric parameters appear as sliders with number boxes (both can be changed while playing).
3. **Play** renders at the chosen frames per second (default 15) and sends to the lights; the dots show the same colors.
4. **Stop (lights off)** stops and switches the lights off. Leaving the screen does the same.

## Known limits

- Wall mode only: one camera position, flat positions (z = 0). LEDs the camera cannot see are interpolated along the string.
- Fixed exposure works on Windows (DirectShow) for cameras that offer it; elsewhere the camera stays automatic.
- Only Twinkly devices; each Scan/Play opens its own connection (a Twinkly login from the phone app or another
  program at the same time can interrupt it).
- Effect parameters: numbers only (no color or palette pickers); slider ranges are guessed from the defaults.
- Closing the window while playing stops and switches the lights off first (up to 5 s); killing the process does not.
- Devices, Timeline and Music screens are placeholders.

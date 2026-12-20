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
4. Pick the camera and press **Start camera**; check the preview.
5. Enter the width of the lit area in meters.
6. Press **Scan**. The string shows all-on, all-off and about 14 blink patterns (roughly 20 s), then switches off.
   **Cancel** stops and switches off.
7. The status line reports how many LEDs were identified; the plot shows green = measured, orange = uncertain,
   red = not seen (placed between its measured neighbours). The result is saved to the installation.

If few LEDs are identified: lower **Pattern brightness** (LEDs blooming into each other), raise **Hold per pattern**
(camera or controller lag, try 700 ms), darken the room, move the camera closer, switch the camera's auto exposure
off in its own settings.

The same scan without the window (prints the result):

```
dotnet run --project src/LightShow.App.Desktop -- --scan 192.168.178.52 [width m] [hold ms] [brightness 0..1] [camera index]
```

## 2. Test effects on the lights

1. Open **Effects** and pick the installation.
2. Pick an effect; its numeric parameters appear as sliders with number boxes (both can be changed while playing).
3. **Play** renders at the chosen frames per second (default 15) and sends to the lights; the dots show the same colors.
4. **Stop (lights off)** stops and switches the lights off. Leaving the screen does the same.

## Known limits

- Wall mode only: one camera position, flat positions (z = 0). LEDs the camera cannot see are interpolated along the string.
- Exposure is not locked: FlashCap has no exposure control, the camera's auto exposure stays on.
- The scan waits a fixed hold time per pattern instead of detecting the change in the picture.
- Only Twinkly devices; each Scan/Play opens its own connection (a Twinkly login from the phone app or another
  program at the same time can interrupt it).
- Effect parameters: numbers only (no color or palette pickers); slider ranges are guessed from the defaults.
- Closing the app while playing does not switch the lights off (press Stop first).
- Devices, Timeline and Music screens are placeholders.

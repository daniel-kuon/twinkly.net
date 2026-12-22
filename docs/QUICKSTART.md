# LightShow quick start

The shortest path from a clone to lights playing an effect. Everything else is in [USER-GUIDE.md](USER-GUIDE.md).

## Run

Desktop (Windows, Linux), needs the .NET 10 SDK:

```
dotnet run --project src/LightShow.App.Desktop
```

Android (sideload), needs `dotnet workload install android` and a phone with USB debugging on:

```
dotnet build src/LightShow.App.Android -c Release -f net10.0-android
adb install -r src/LightShow.App.Android/bin/Release/net10.0-android/net.lightshow.app-Signed.apk
```

Data is saved in `Documents\LightShow` (set `LIGHTSHOW_WORKSPACE` to use another folder; on Android it is the
app's own files folder). Starting the app never lights anything.

## First show in six steps

The installation picked in the bar at the top is the one every screen works on. A small **?** beside a heading or
field explains it (hover, or click).

On the first start the app opens **New lights**, a wizard that does steps 1 to 4 below in order: tick the lights,
name the installation and pick its shape, (optionally) test the speed, scan, **Fix automatically**, check. Later it
is in the navigation and behind **Set up new lights…** on Devices and Installations. **Cancel** leaves it; the
steps by hand:

1. **Devices**: press **Search the network**, or type the controller's IP (e.g. `192.168.178.52`) and press **Add**.
   **Identify (blink)** or **Test colors** shows which string it is.
2. **Installations**: **New**, give it a name, tick its devices. Then **Scan** (opens the Scan screen on it).
3. **Scan**, step **1 Scan**: choose **Tree (3D, walk around it)** or **Wall (2D, one picture)** and enter the height
   or width in meters. Darken the room. **Start camera**; with **Fixed exposure** on the picture should be dark with
   the lights as small bright dots (slider left = darker). Capturing flashes the lights. Each place you take a
   picture from is a **view**.
   - Wall: stand in front, hold still, **Capture this view**, then **Save**.
   - Tree: **Capture this view**, walk an eighth of the way around, capture again, about 8 times. The text above
     the button says what to do next and the ring shows which sides are covered. Then **Save**.
4. **Scan**, steps **2 Fix** and **3 Check** (optional): look at the orange and red LEDs, fix the wrong ones
   or press **Fill gaps**, **Save**.
5. **Show**: double-click an effect in the list on the left (it becomes a clip on the timeline), tick **On the real
   lights** in the row above the lanes and press **▶**. **■** or **Turn off** in the top bar stops and switches the lights off. **◀|** and **|▶**
   step one frame; **Music…** picks a song for the timeline. **Save** in the top bar.
6. **Bake** (under Output): store a stretch of the open show on the controllers so it plays without the app.

## If something goes wrong

- Lights stay on after a crash or a killed process: `dotnet run --project src/LightShow.App.Desktop -- --off <ip>`.
- "The camera is not delivering frames": unplug the webcam and plug it in again, then **Start camera**.
- Few LEDs identified: darker exposure first, then lower **Pattern brightness**; see Troubleshooting in the guide.
- The Twinkly phone app took the controller: close it, then press **Connect** on the Devices screen (or just start again).

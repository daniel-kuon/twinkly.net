using Avalonia;
using FlashCap;
using LightShow.App.Desktop.Platform;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Wall scan without the window, for a quick check from a terminal:
        //   --scan <ip> [width m] [hold ms; "400+" = wait for the camera to see each change instead, the default] [brightness 0..1] [camera index]
        //          [exposure, default -8, or "auto"] [--dump <folder>]
        if (args is ["--scan", var address, ..])
        {
            int dump = Array.IndexOf(args, "--dump"); // --dump <folder>: save the captured frames and decoder statistics
            string? dumpFolder = dump >= 0 && dump + 1 < args.Length ? args[dump + 1] : null;
            if (dump >= 0) args = [.. args.Take(dump), .. args.Skip(dump + 2)];
            return ScanAsync(address, Arg(args, 2, 1.0), args.Length > 3 ? args[3] : "400+", Arg(args, 4, 0.5), (int)Arg(args, 5, 0), dumpFolder,
                args.Length > 6 && args[6] == "auto" ? null : (int)Arg(args, 6, -8)).GetAwaiter().GetResult();
        }

        // Fill the gaps of a saved scan (the LEDs it did not see) without the window:
        //   --fill-gaps <installation name or id> [camera index] [exposure, default -8, or "auto"] [hold ms] [--save]
        // Without --save nothing is written. With it the installation is saved (the old file is kept beside it as
        // <id>.json.before-gaps) if what was placed lies where its string neighbours are.
        if (args is ["--fill-gaps", var installation, ..])
        {
            bool save = args.Contains("--save");
            args = [.. args.Where(a => a != "--save")];
            return FillGapsAsync(installation, (int)Arg(args, 2, 0), args.Length > 3 && args[3] == "auto" ? null : (int)Arg(args, 3, GapFillService.DarkExposure),
                Arg(args, 4, 400), save).GetAwaiter().GetResult();
        }

        if (args is ["--off", var ip]) // switch a device off, e.g. after a scan that was killed
            return OffAsync(ip).GetAwaiter().GetResult();

        if (args is ["--cameras"]) // what a scan would pick from, by index
        {
            Console.WriteLine(string.Join(Environment.NewLine, new FlashCapCameraSource().ListCameras().Select((name, i) => $"{i}: {name}")));
            foreach (var d in new CaptureDevices().EnumerateDescriptors()) // a camera without formats is not offered: busy or stuck
                Console.WriteLine($"  found: {d.Name} ({d.DeviceType}), {d.Characteristics.Length} formats");
            return 0;
        }

        // Decode a folder written by --dump again (no lights, no camera): --decode <folder> <led count>
        if (args is ["--decode", var folder, var count])
            return Decode(folder, int.Parse(count));

        App.RegisterPlatformServices = services => services.AddSingleton<ICameraSource, FlashCapCameraSource>()
            .AddSingleton<IAudioDecoder>(OperatingSystem.IsWindows() ? new MediaFoundationAudioDecoder() : new FfmpegAudioDecoder()); // m4a, aac, mp4
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();

    private static double Arg(string[] args, int i, double fallback) =>
        i < args.Length && double.TryParse(args[i], System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : fallback;

    private static int Decode(string folder, int ledCount)
    {
        static GrayImage Load(string path)
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(path);
            using var gray = bitmap.Copy(SkiaSharp.SKColorType.Gray8);
            var pixels = new byte[gray.Width * gray.Height];
            for (int y = 0; y < gray.Height; y++) gray.GetPixelSpan().Slice(y * gray.RowBytes, gray.Width).CopyTo(pixels.AsSpan(y * gray.Width));
            return new GrayImage(gray.Width, gray.Height, pixels);
        }

        StopCapture Read(string from)
        {
            var frames = Directory.GetFiles(from, "*.png").Order().Select(Load).ToArray();
            return new StopCapture(frames[0], frames[1], frames[2..^1], frames[^1]);
        }

        var codes = CodeBook.Create(ledCount);
        var capture = Read(folder);
        var d = new DecodeDiagnostics();
        var seen = StopDecoder.Decode(capture, codes, d);
        Console.WriteLine($"Blobs: all-on {d.ReferenceBlobs}, all-on-end {d.EndBlobs}, patterns {string.Join(' ', d.PatternBlobs)}");
        Console.WriteLine($"Decoded {d.Decoded}; drift {d.DriftPixels:0.00} px; unaligned frame {d.UnalignedFrame}");
        Console.WriteLine($"Suspect causes: unmatched {d.UnmatchedBlobs}, double {d.DoubleBlobs}, flux {d.FluxMismatches}; flux ratio 5/25/50/75/95 %: {string.Join(' ', d.FluxRatioPercentiles.Select(r => r.ToString("0.00")))}");
        foreach (var group in Enumerable.Range(0, d.Reasons.Length).GroupBy(i => d.Reasons[i]).OrderBy(g => g.Key))
        {
            float[] Pct(Func<int, float> of) { var v = group.Select(of).Order().ToArray(); return [v[v.Length / 10], v[v.Length / 2], v[v.Length * 9 / 10]]; }
            Console.WriteLine($"{(group.Key == DropReason.None ? "Kept" : group.Key.ToString()),-12} {group.Count(),4}  peak 10/50/90 %: {string.Join(' ', Pct(i => d.Peaks[i]))}  area: {string.Join(' ', Pct(i => d.Areas[i]))}" +
                              $"  dark level: {string.Join(' ', Pct(i => capture.AllOff[(int)d.Centers[i].X, (int)d.Centers[i].Y]))}");
        }
        // The other passes of the stop (pass2, pass3, …), put together as the scan does; one device assumed.
        var service = new StopCaptureService();
        foreach (string pass in Directory.GetDirectories(folder, "pass*").Order())
        {
            var more = StopDecoder.Decode(Read(pass), codes);
            seen = StopCaptureService.Merge(seen, more, service.PassAgreementPixels);
            Console.WriteLine($"{Path.GetFileName(pass)}: decoded {more.ById.Count}, together {seen.ById.Count}");
        }
        var leds = Installation.CreateUnscanned([new DeviceInfo("d", "", "", "", ledCount, ColorFormat.Rgb)]).Leds;
        var kept = StopCaptureService.DropChainOutliers(seen.ById, leds, service.ChainOutlierFactor);
        Console.WriteLine($"Result: {kept.Count} LEDs ({seen.ById.Count - kept.Count} left out as away from their string neighbours)");
        seen = seen with { ById = kept };
        File.WriteAllLines(Path.Combine(folder, "decoded.csv"), seen.ById.OrderBy(o => o.Key).Select(o =>
            FormattableString.Invariant($"{o.Key},{o.Value.Pixel.X:0.0},{o.Value.Pixel.Y:0.0},{o.Value.Quality}")));
        var ids = seen.ById.Keys.Order().ToArray();
        var steps = ids.Zip(ids.Skip(1)).Where(p => p.Second == p.First + 1)
            .Select(p => System.Numerics.Vector2.Distance(seen.ById[p.First].Pixel, seen.ById[p.Second].Pixel)).Order().ToArray();
        if (steps.Length > 0)
            Console.WriteLine($"Chain check: {steps.Count(s => s > 3 * steps[steps.Length / 2])} of {steps.Length} neighbor pairs more than 3x the median ({steps[steps.Length / 2]:0.0} px) apart; largest {steps[^1]:0.0} px");
        return 0;
    }

    private static async Task<int> OffAsync(string address)
    {
        try
        {
            var access = new DeviceAccess();
            await using var device = access.Open(await access.ProbeAsync(address));
            await device.ConnectAsync();
            await device.SetOffAsync();
            Console.WriteLine($"{device.Name} is off.");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine("Switching off failed: " + e.Message);
            return 1;
        }
    }

    private static async Task<int> FillGapsAsync(string installation, int cameraIndex, int? exposure, double holdMs, bool save)
    {
        var camera = new FlashCapCameraSource();
        var service = new GapFillService { Hold = TimeSpan.FromMilliseconds(holdMs) };
        // Ctrl+C ends the pass, which switches the lights off, instead of killing the process with them on.
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            var workspace = Workspace.Open(Workspace.DefaultRoot);
            string id = InstallationChoice.Load(workspace).FirstOrDefault(c => c.Id == installation || c.Name == installation)?.Id
                        ?? throw new InvalidOperationException($"No installation '{installation}' in {workspace.Root}.");
            var inst = workspace.LoadInstallation(id);
            int gaps = GapFillService.Gaps(inst.Leds).Count;
            Console.WriteLine($"{inst.Name}: {inst.Leds.Count} LEDs ({inst.Mode}), {gaps} without a measured position.");
            if (gaps == 0) return 0;

            var access = new DeviceAccess();
            await using var session = new DeviceSession((driver, address) => access.Open(new DeviceInfo("", driver, address, address, 0, ColorFormat.Rgb)));
            using var lease = await session.AcquireAsync("fill gaps", stop.Token);
            var devices = await session.ConnectAsync(inst, stop.Token);
            Console.WriteLine("Cameras: " + string.Join(", ", camera.ListCameras()));
            await camera.StartAsync(cameraIndex, stop.Token);
            await camera.NextFrameAsync(stop.Token);
            if (exposure is { } e) Console.WriteLine($"Exposure {e} (range {camera.ExposureRange}): {(camera.SetExposure(e) ? "set" : "NOT set")}");
            await Task.Delay(2000, stop.Token); // let the camera's exposure settle

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await service.FillAsync(inst, devices, camera, new Dictionary<int, List<LedRay>>(), Console.WriteLine, stop.Token);
            foreach (var (led, placement) in result.Placed) GapFillService.Apply(inst.Leds[led], placement);
            Console.WriteLine($"Pass took {sw.Elapsed.TotalSeconds:0.0} s. {result.Summary}{service.TakeOffWarning()}");
            Console.WriteLine("Placed: " + string.Join(' ', result.Placed.Keys.Order()));
            Console.WriteLine("Left: " + string.Join(' ', result.Left));
            var away = GapFillService.AwayFromNeighbours(inst.Leds, result.Placed.Keys, new GapFillService().NeighbourFitFactor);
            Console.WriteLine($"Neighbour check: {away.Count} of {result.Placed.Count} placed LEDs are farther from a string neighbour than usual" +
                              (away.Count > 0 ? ": " + string.Join(' ', away) : "."));
            if (!save || result.Placed.Count == 0) Console.WriteLine("Nothing saved.");
            else if (away.Count > 0) Console.WriteLine("Not saved: the placed LEDs do not all lie where their neighbours are.");
            else
            {
                // The first copy is the scan as it was before any gap was filled: a later pass must not replace it.
                string file = Path.Combine(workspace.InstallationsFolder, id + ".json"), before = file + ".before-gaps";
                if (!File.Exists(before)) File.Copy(file, before);
                workspace.SaveInstallation(id, inst);
                Console.WriteLine($"Saved '{inst.Name}'; the file as it was before the first gap pass is {before}.");
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Cancelled. Nothing saved." + (service.TakeOffWarning() is { Length: > 0 } warning ? warning : " The lights are off."));
            return 1;
        }
        catch (Exception e)
        {
            Console.WriteLine("Filling gaps failed: " + e.Message + service.TakeOffWarning());
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            await camera.StopAsync();
        }
    }

    private static async Task<int> ScanAsync(string address, double width, string hold, double brightness, int cameraIndex, string? dumpFolder, int? exposure)
    {
        var camera = new FlashCapCameraSource();
        try
        {
            var workspace = Workspace.Open(Workspace.DefaultRoot);
            var access = new DeviceAccess();
            var info = await access.ProbeAsync(address);
            Console.WriteLine($"{info.Name}: {info.PixelCount} LEDs ({info.Format})");

            // The installation that is just this device, or a new one.
            string? id = workspace.InstallationIds().FirstOrDefault(i =>
            {
                try { return workspace.LoadInstallation(i).Devices is [var only] && only.Id == info.Id; }
                catch (Exception) { return false; }
            });
            var inst = id == null ? Installation.CreateUnscanned([info]) : workspace.LoadInstallation(id);
            if (id == null) inst.Name = info.Name;
            id ??= Guid.NewGuid().ToString("N");

            Console.WriteLine("Cameras: " + string.Join(", ", camera.ListCameras()));
            await camera.StartAsync(cameraIndex);
            if (exposure is { } e) Console.WriteLine($"Exposure {e} (range {camera.ExposureRange}): {(camera.SetExposure(e) ? "set" : "NOT set")}");
            await Task.Delay(2000); // let the camera's exposure settle
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var stop = await QuickScan.ScanWallAsync(inst, access, camera, (float)width, new StopCaptureService
            {
                WaitForChange = hold.EndsWith('+'), Brightness = (float)brightness,
                Hold = TimeSpan.FromMilliseconds(double.Parse(hold.TrimEnd('+'), System.Globalization.CultureInfo.InvariantCulture)),
            }, Console.WriteLine, dumpFolder: dumpFolder);
            int seen = stop.Observations.ById.Count;
            Console.WriteLine($"Stop took {sw.Elapsed.TotalSeconds:0.0} s; passes decoded {string.Join(" + ", stop.Passes.Select(p => p.Observations.ById.Count))}; " +
                              $"drift {stop.Observations.DriftPixels:0.00} px{(stop.Retake ? " - camera moved, retake" : "")}.");
            workspace.SaveInstallation(id, inst);
            Console.WriteLine($"Identified {seen} of {inst.Leds.Count} LEDs; {inst.Leds.Count(l => l.Status == LedStatus.Uncertain)} uncertain. Saved '{inst.Name}' ({id}).");
            var (pairs, outliers, median) = QuickScan.ChainCheck(inst);
            Console.WriteLine($"Chain check: {outliers} of {pairs} measured neighbor pairs are more than 3x the median distance ({median * 100:0.0} cm) apart.");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine("Scan failed: " + e.Message);
            return 1;
        }
        finally
        {
            await camera.StopAsync();
        }
    }
}

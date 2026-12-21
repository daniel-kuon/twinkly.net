using Avalonia;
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
        //   --scan <ip> [width m] [hold ms] [brightness 0..1] [camera index] [exposure, default -8, or "auto"] [--dump <folder>]
        if (args is ["--scan", var address, ..])
        {
            int dump = Array.IndexOf(args, "--dump"); // --dump <folder>: save the captured frames and decoder statistics
            string? dumpFolder = dump >= 0 && dump + 1 < args.Length ? args[dump + 1] : null;
            if (dump >= 0) args = [.. args.Take(dump), .. args.Skip(dump + 2)];
            return ScanAsync(address, Arg(args, 2, 1.0), Arg(args, 3, 400), Arg(args, 4, 0.5), (int)Arg(args, 5, 0), dumpFolder,
                args.Length > 6 && args[6] == "auto" ? null : (int)Arg(args, 6, -8)).GetAwaiter().GetResult();
        }

        // Decode a folder written by --dump again (no lights, no camera): --decode <folder> <led count>
        if (args is ["--decode", var folder, var count])
            return Decode(folder, int.Parse(count));

        App.RegisterPlatformServices = services => services.AddSingleton<ICameraSource, FlashCapCameraSource>();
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

        var frames = Directory.GetFiles(folder, "*.png").Order().Select(Load).ToArray();
        var capture = new StopCapture(frames[0], frames[1], frames[2..^1], frames[^1]);
        var d = new DecodeDiagnostics();
        var seen = StopDecoder.Decode(capture, CodeBook.Create(ledCount), d);
        Console.WriteLine($"Blobs: all-on {d.ReferenceBlobs}, all-on-end {d.EndBlobs}, patterns {string.Join(' ', d.PatternBlobs)}");
        Console.WriteLine($"Decoded {d.Decoded}; drift {d.DriftPixels:0.00} px; unaligned frame {d.UnalignedFrame}");
        Console.WriteLine($"Suspect causes: unmatched {d.UnmatchedBlobs}, double {d.DoubleBlobs}, flux {d.FluxMismatches}; flux ratio 5/25/50/75/95 %: {string.Join(' ', d.FluxRatioPercentiles.Select(r => r.ToString("0.00")))}");
        foreach (var group in Enumerable.Range(0, d.Reasons.Length).GroupBy(i => d.Reasons[i]).OrderBy(g => g.Key))
        {
            float[] Pct(Func<int, float> of) { var v = group.Select(of).Order().ToArray(); return [v[v.Length / 10], v[v.Length / 2], v[v.Length * 9 / 10]]; }
            Console.WriteLine($"{(group.Key == DropReason.None ? "Kept" : group.Key.ToString()),-12} {group.Count(),4}  peak 10/50/90 %: {string.Join(' ', Pct(i => d.Peaks[i]))}  area: {string.Join(' ', Pct(i => d.Areas[i]))}" +
                              $"  dark level: {string.Join(' ', Pct(i => capture.AllOff[(int)d.Centers[i].X, (int)d.Centers[i].Y]))}");
        }
        var ids = seen.ById.Keys.Order().ToArray();
        var steps = ids.Zip(ids.Skip(1)).Where(p => p.Second == p.First + 1)
            .Select(p => System.Numerics.Vector2.Distance(seen.ById[p.First].Pixel, seen.ById[p.Second].Pixel)).Order().ToArray();
        if (steps.Length > 0)
            Console.WriteLine($"Chain check: {steps.Count(s => s > 3 * steps[steps.Length / 2])} of {steps.Length} neighbor pairs more than 3x the median ({steps[steps.Length / 2]:0.0} px) apart; largest {steps[^1]:0.0} px");
        return 0;
    }

    private static async Task<int> ScanAsync(string address, double width, double holdMs, double brightness, int cameraIndex, string? dumpFolder, int? exposure)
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
            int seen = await QuickScan.ScanWallAsync(inst, access, camera, (float)width, TimeSpan.FromMilliseconds(holdMs), (float)brightness, Console.WriteLine, dumpFolder: dumpFolder);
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

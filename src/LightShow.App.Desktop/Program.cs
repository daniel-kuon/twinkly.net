using Avalonia;
using LightShow.App.Desktop.Platform;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Wall scan without the window, for a quick check from a terminal:
        //   --scan <ip> [width m] [hold ms] [brightness 0..1] [camera index]
        if (args is ["--scan", var address, ..])
            return ScanAsync(address, Arg(args, 2, 1.0), Arg(args, 3, 400), Arg(args, 4, 0.5), (int)Arg(args, 5, 0)).GetAwaiter().GetResult();

        App.RegisterPlatformServices = services => services.AddSingleton<ICameraSource, FlashCapCameraSource>();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();

    private static double Arg(string[] args, int i, double fallback) =>
        i < args.Length && double.TryParse(args[i], System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : fallback;

    private static async Task<int> ScanAsync(string address, double width, double holdMs, double brightness, int cameraIndex)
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
            await Task.Delay(2000); // let the camera's auto exposure settle
            int seen = await QuickScan.ScanWallAsync(inst, access, camera, (float)width, TimeSpan.FromMilliseconds(holdMs), (float)brightness, Console.WriteLine);
            workspace.SaveInstallation(id, inst);
            Console.WriteLine($"Identified {seen} of {inst.Leds.Count} LEDs; {inst.Leds.Count(l => l.Status == LedStatus.Uncertain)} uncertain. Saved '{inst.Name}' ({id}).");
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

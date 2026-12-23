using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using LightShow.Twinkly;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App;

public partial class App : Application
{
    /// <summary>Set by a platform head before the app starts, to register its services (camera, audio, file picker).</summary>
    public static Action<IServiceCollection>? RegisterPlatformServices { get; set; }

    /// <summary>Available once a window or main view exists.</summary>
    public static IServiceProvider Services { get; private set; } = null!;

    static App()
    {
        LightShow.App.Controls.SliderWheel.Register(); // every slider of the app takes the mouse wheel
        // Above the control: at the pointer (the default) a big mouse cursor covers the tooltip.
        ToolTip.TipProperty.Changed.AddClassHandler<Control>((control, _) =>
        {
            control.SetCurrentValue(ToolTip.PlacementProperty, PlacementMode.Top);
            control.SetCurrentValue(ToolTip.VerticalOffsetProperty, -4);
        });
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Nothing here talks to a device: starting the app never lights the string.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow { DataContext = CreateShell() };
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
            single.MainView = new MainView { DataContext = CreateShell() };

        base.OnFrameworkInitializationCompleted();
    }

    private static ShellViewModel CreateShell()
    {
        var services = ConfigureServices(Workspace.Open(Workspace.DefaultRoot));
        RegisterPlatformServices?.Invoke(services);
        Services = services.BuildServiceProvider();

        // Best effort for the ways out that skip the window's close hook: output stopped and every connected device
        // off before the process ends.
        var shell = Services.GetRequiredService<ShellViewModel>();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => shell.LightsOffNow(TimeSpan.FromSeconds(2));
        // A crash: first what is only in memory (the show's last change, corrections), then the lights.
        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            shell.PersistNow();
            shell.LightsOffNow(TimeSpan.FromSeconds(2));
        };
        return shell;
    }

    // Short timeout: the controllers are on the local network, and a wrong address should fail while the user watches.
    private static readonly HttpClient DeviceHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>Everything the shared app registers: workspace, settings and the screens in navigation order.</summary>
    /// <param name="settings">Tests pass their own; otherwise <see cref="SettingsService"/> reads and saves them.</param>
    public static IServiceCollection ConfigureServices(Workspace workspace, AppSettings? settings = null)
    {
        var services = new ServiceCollection().AddSingleton(workspace).AddSingleton<StartupInfo>();
        if (settings != null) services.AddSingleton(settings);
        else services.AddSingleton<SettingsService>().AddSingleton(s => s.GetRequiredService<SettingsService>().Settings);

        return services
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IDeviceDiscovery, TwinklyDiscovery>()
            .AddSingleton<DeviceFactory>(_ => (driver, address) => driver == TwinklyDiscovery.Driver
                ? new TwinklyDevice(address, DeviceHttp)
                : throw new NotSupportedException($"No driver for '{driver}' devices."))
            // A device is reached where the device list has it now, also by installations saved before it moved.
            .AddSingleton(s => new DeviceSession(s.GetRequiredService<DeviceFactory>(), s.GetRequiredService<TimeProvider>(), id =>
            {
                try { return workspace.LoadRegistry().Find(id)?.Address; }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
            }))
            .AddSingleton<OutputEngine>()
            .AddSingleton<ShowDocument>()
            // The wizard drives the Devices and the Scan screen's own view models; it comes first in the navigation.
            .AddSingleton<DevicesViewModel>()
            .AddSingleton<PageViewModel>(s => new SetupWizardViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetRequiredService<DevicesViewModel>(),
                s.GetRequiredService<ScanPageViewModel>(), s.GetService<ICameraSource>() != null,
                title => s.GetRequiredService<ShellViewModel>().NavigateCommand.Execute(title)))
            .AddSingleton<PageViewModel>(s => s.GetRequiredService<DevicesViewModel>())
            .AddSingleton<PageViewModel>(s => new InstallationsViewModel(workspace, s.GetRequiredService<AppSettings>(),
                () =>
                {
                    s.GetRequiredService<ScanPageViewModel>().Step = ScanStep.Scan;
                    s.GetRequiredService<ShellViewModel>().NavigateCommand.Execute("Scan");
                }))
            // The steps of the Scan screen.
            .AddSingleton(s => new ScanViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetService<ICameraSource>(),
                s.GetRequiredService<DeviceSession>(), s.GetRequiredService<OutputEngine>()))
            .AddSingleton(s => new CorrectionViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetRequiredService<OutputEngine>(),
                s.GetRequiredService<DeviceSession>(), s.GetService<ICameraSource>()))
            .AddSingleton<ScanPageViewModel>()
            .AddSingleton<PageViewModel>(s => s.GetRequiredService<ScanPageViewModel>())
            // The two parts of the Show screen, on one open show.
            .AddSingleton(s => new EffectTestViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetRequiredService<OutputEngine>(),
                document: s.GetRequiredService<ShowDocument>()))
            .AddSingleton(s => new TimelineViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetRequiredService<OutputEngine>(),
                s.GetRequiredService<MusicViewModel>(), s.GetRequiredService<IAudioPlayer>(), s.GetRequiredService<IFilePicker>(),
                document: s.GetRequiredService<ShowDocument>()))
            .AddSingleton<PageViewModel>(s => new ShowViewModel(s.GetRequiredService<EffectTestViewModel>(), s.GetRequiredService<TimelineViewModel>(),
                s.GetRequiredService<MusicViewModel>(), s.GetRequiredService<OutputEngine>()))
            .AddSingleton<IAudioPlayer, SoundFlowAudioPlayer>() // loads nothing native before its first use
            .AddSingleton<IFilePicker, StorageFilePicker>()
            .AddSingleton<CalibrationViewModel>(s => new CalibrationViewModel(workspace, s.GetRequiredService<AppSettings>(),
                s.GetRequiredService<IAudioPlayer>(), s.GetRequiredService<OutputEngine>()))
            .AddSingleton<MusicViewModel>(s => new MusicViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetRequiredService<IAudioPlayer>(),
                s.GetRequiredService<CalibrationViewModel>(), decoder: s.GetService<IAudioDecoder>())) // registered by the platform head
            .AddSingleton<BakeService>()
            // The two screens of Output, on one bake view model.
            .AddSingleton(s => new BakeViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetRequiredService<BakeService>(), s.GetRequiredService<ShowDocument>()))
            .AddSingleton<PageViewModel>(s => s.GetRequiredService<BakeViewModel>())
            .AddSingleton<PageViewModel>(s => new BackupPageViewModel(s.GetRequiredService<BakeViewModel>()))
            .AddSingleton<PageViewModel>(s => new SettingsViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetService<IFilePicker>()))
            .AddSingleton<ShellViewModel>();
    }
}

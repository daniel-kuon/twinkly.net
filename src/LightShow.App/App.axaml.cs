using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App;

public partial class App : Application
{
    /// <summary>Set by a platform head before the app starts, to register its services (camera, audio, file picker).</summary>
    public static Action<IServiceCollection>? RegisterPlatformServices { get; set; }

    /// <summary>Available once a window or main view exists.</summary>
    public static IServiceProvider Services { get; private set; } = null!;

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
        return Services.GetRequiredService<ShellViewModel>();
    }

    /// <summary>A shell over this workspace with these settings, without platform services (tests).</summary>
    public static ShellViewModel CreateShell(Workspace workspace, AppSettings settings) =>
        ConfigureServices(workspace, settings).BuildServiceProvider().GetRequiredService<ShellViewModel>();

    /// <summary>Everything the shared app registers: workspace, settings and the screens in navigation order.</summary>
    /// <param name="settings">Tests pass their own; otherwise <see cref="SettingsService"/> reads and saves them.</param>
    public static IServiceCollection ConfigureServices(Workspace workspace, AppSettings? settings = null)
    {
        var services = new ServiceCollection().AddSingleton(workspace).AddSingleton<StartupInfo>();
        if (settings != null) services.AddSingleton(settings);
        else services.AddSingleton<SettingsService>().AddSingleton(s => s.GetRequiredService<SettingsService>().Settings);

        return services
            .AddSingleton(_ => new PageViewModel("Devices"))
            .AddSingleton<PageViewModel>(s => new InstallationsViewModel(workspace, s.GetRequiredService<AppSettings>(),
                () => s.GetRequiredService<ShellViewModel>().NavigateCommand.Execute("Scan")))
            .AddSingleton<PageViewModel>(s => new ScanViewModel(workspace, s.GetRequiredService<AppSettings>(), s.GetService<ICameraSource>()))
            .AddSingleton<PageViewModel>(s => new EffectTestViewModel(workspace, s.GetRequiredService<AppSettings>()))
            .AddSingleton(_ => new PageViewModel("Timeline"))
            .AddSingleton(_ => new PageViewModel("Music"))
            .AddSingleton<PageViewModel>(s => new SettingsViewModel(workspace, s.GetRequiredService<AppSettings>()))
            .AddSingleton<ShellViewModel>();
    }
}

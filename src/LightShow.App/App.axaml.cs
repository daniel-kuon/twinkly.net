using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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
        var workspace = Workspace.Open(Workspace.DefaultRoot);
        AppSettings settings;
        string? notice = null;
        try { settings = workspace.LoadSettings(); }
        catch (InvalidDataException e)
        {
            settings = new AppSettings();
            notice = $"Settings could not be read, using defaults. {e.Message}";
        }

        var services = new ServiceCollection()
            .AddSingleton(workspace)
            .AddSingleton(settings)
            .AddSingleton(s => new ShellViewModel(s.GetRequiredService<Workspace>(), s.GetRequiredService<AppSettings>(), notice));
        RegisterPlatformServices?.Invoke(services);
        Services = services.BuildServiceProvider();
        return Services.GetRequiredService<ShellViewModel>();
    }
}

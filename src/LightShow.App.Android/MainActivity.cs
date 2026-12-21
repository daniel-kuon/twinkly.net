using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Avalonia.Android;
using LightShow.App.Android.Platform;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App.Android;

[Application]
public class AndroidApp(IntPtr handle, JniHandleOwnership transfer) : AvaloniaAndroidApplication<App>(handle, transfer)
{
    // Before the app builds its services, whenever that is.
    static AndroidApp() =>
        App.RegisterPlatformServices = services => services.AddSingleton<ICameraSource>(new Camera2CameraSource(() => MainActivity.Current))
            .AddSingleton<IAudioDecoder, MediaCodecAudioDecoder>(); // m4a, aac, mp4
}

[Activity(
    Label = "LightShow",
    Theme = "@style/LightShowTheme",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    /// <summary>The activity on screen, for what needs one (permission requests).</summary>
    public static MainActivity? Current { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);
    }

    /// <summary>Another app is in front (or the screen is off): the camera is let go. A capture that was under way
    /// ends with a message and switches its lights off.</summary>
    protected override void OnPause()
    {
        base.OnPause();
        _ = App.Services?.GetService<ICameraSource>()?.StopAsync();
    }

    protected override void OnStop()
    {
        base.OnStop();
        if (IsFinishing) Shutdown();
    }

    protected override void OnDestroy()
    {
        if (IsFinishing) Shutdown();
        if (Current == this) Current = null;
        base.OnDestroy();
    }

    /// <summary>The app is being closed for good: what plays stops and the lights go off, as far as that can be done
    /// in three seconds (Android does not wait longer for an activity).</summary>
    private static void Shutdown() => App.Services?.GetService<ShellViewModel>()?.ShutdownNow(TimeSpan.FromSeconds(3));

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        Camera2CameraSource.OnPermissionResult(requestCode, grantResults);
    }
}

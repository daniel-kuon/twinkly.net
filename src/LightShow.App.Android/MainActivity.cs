using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Avalonia.Android;
using LightShow.App.Android.Platform;
using LightShow.App.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App.Android;

[Application]
public class AndroidApp(IntPtr handle, JniHandleOwnership transfer) : AvaloniaAndroidApplication<App>(handle, transfer)
{
    // Before the app builds its services, whenever that is.
    static AndroidApp() =>
        App.RegisterPlatformServices = services => services.AddSingleton<ICameraSource>(new Camera2CameraSource(() => MainActivity.Current));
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

    protected override void OnDestroy()
    {
        if (Current == this) Current = null;
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        Camera2CameraSource.OnPermissionResult(requestCode, grantResults);
    }
}

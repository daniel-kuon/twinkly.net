using Android.App;
using Android.Content.PM;
using Android.Runtime;
using Avalonia.Android;

namespace LightShow.App.Android;

[Application]
public class AndroidApp(IntPtr handle, JniHandleOwnership transfer) : AvaloniaAndroidApplication<App>(handle, transfer);

[Activity(
    Label = "LightShow",
    Theme = "@style/LightShowTheme",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity;

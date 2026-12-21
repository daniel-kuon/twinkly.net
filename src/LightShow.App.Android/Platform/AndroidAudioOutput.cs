using System.Runtime.CompilerServices;
using Android.Content;
using Android.Media;
using LightShow.App.Platform;

namespace LightShow.App.Android.Platform;

/// <summary>Names the audio output in use, for the latency kept per output: miniaudio on Android only knows
/// "the default device", whether that is the speaker or a Bluetooth box.</summary>
internal static class AndroidAudioOutput
{
    // Runs when the head is loaded, before the app builds its services. Needs no change to the activity.
#pragma warning disable CA2255 // module initializer outside a library: meant so
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => SoundFlowAudioPlayer.PlatformOutputName = Current;

    // ponytail: Android does not say where media goes before API 31, so this guesses by its usual order:
    // Bluetooth, then anything plugged in, then the speaker. Ask AudioManager's routing if a phone gets it wrong.
    private static string? Current()
    {
        if (global::Android.App.Application.Context.GetSystemService(Context.AudioService) is not AudioManager audio) return null;
        var outputs = audio.GetDevices(GetDevicesTargets.Outputs) ?? [];
        var device = outputs.FirstOrDefault(d => d.Type == AudioDeviceType.BluetoothA2dp)
                     ?? outputs.FirstOrDefault(d => d.Type is AudioDeviceType.WiredHeadset or AudioDeviceType.WiredHeadphones or AudioDeviceType.UsbDevice);
        if (device == null) return "Phone speaker";
        return device.ProductName is { Length: > 0 } name ? $"{name} ({device.Type})" : device.Type.ToString();
    }
}

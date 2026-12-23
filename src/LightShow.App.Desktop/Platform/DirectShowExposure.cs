using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace LightShow.App.Desktop.Platform;

/// <summary>Manual exposure of a webcam through DirectShow's IAMCameraControl. The setting belongs to the camera, so it
/// also applies to the stream another component (FlashCap) has open.</summary>
// The camera's COM object only works in the apartment it was made in (it has no proxy: from the window's STA thread every
// call fails with E_NOINTERFACE), so all calls go through OnPool, whose threads share one apartment (MTA).
// ponytail: the camera is found by its name; with two cameras of the same name the first one is taken.
[SupportedOSPlatform("windows")]
internal sealed class DirectShowExposure
{
    private const int Exposure = 4, Focus = 6, Auto = 1, Manual = 2;
    private readonly IAMCameraControl _control;

    private DirectShowExposure(IAMCameraControl control, int min, int max) => (_control, Min, Max) = (control, min, max);

    /// <summary>The camera's exposure range, in its own steps (UVC: log2 of seconds, so -7 = 1/128 s).</summary>
    public int Min { get; }
    public int Max { get; }

    /// <summary>Null if the camera is not found or has no exposure control.</summary>
    public static DirectShowExposure? Open(string cameraName) => OnPool(() => Find(cameraName), null);

    private static DirectShowExposure? Find(string cameraName)
    {
        try
        {
            var devices = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("62BE5D10-60EB-11d0-BD3B-00A0C911CE86"))!)!;
            var videoInputs = new Guid("860BB310-5D01-11d0-BD3B-00A0C911CE86");
            if (devices.CreateClassEnumerator(ref videoInputs, out var monikers, 0) != 0 || monikers == null) return null;
            var one = new IMoniker[1];
            while (monikers.Next(1, one, IntPtr.Zero) == 0)
            {
                Guid bagId = typeof(IPropertyBag).GUID, filterId = new("56a86895-0ad4-11ce-b03a-0020af0ba770");
                one[0].BindToStorage(null!, null, ref bagId, out object bag);
                if (((IPropertyBag)bag).Read("FriendlyName", out object name, IntPtr.Zero) != 0 || name as string != cameraName) continue;
                one[0].BindToObject(null!, null, ref filterId, out object filter);
                if (filter is IAMCameraControl control && control.GetRange(Exposure, out int min, out int max, out _, out _, out _) == 0)
                    return new DirectShowExposure(control, min, max);
                return null;
            }
        }
        catch (Exception e) when (e is COMException or InvalidCastException or NotSupportedException or NullReferenceException) { }
        return null;
    }

    /// <param name="value">Null = automatic.</param>
    public bool Set(int? value) =>
        OnPool(() => value is { } v ? _control.Set(Exposure, Math.Clamp(v, Min, Max), Manual) == 0 : _control.Set(Exposure, 0, Auto) == 0, false);

    /// <summary>Stops the autofocus where the lens is now (true) or hands the focus back to it (false).</summary>
    /// <returns>False if the camera has no focus control (a fixed lens needs none).</returns>
    public bool HoldFocus(bool hold) =>
        OnPool(() => _control.Get(Focus, out int at, out _) == 0 && _control.Set(Focus, at, hold ? Manual : Auto) == 0, false);

    /// <summary>Lets go of the camera now, not when the garbage collector comes by. Not to be used after.</summary>
    public void Release() => OnPool(() => Marshal.ReleaseComObject(_control), 0);

    /// <returns><paramref name="failed"/> if the camera does not play along (unplugged, let go of).</returns>
    private static T OnPool<T>(Func<T> call, T failed)
    {
        try { return Task.Run(call).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is COMException or InvalidCastException or InvalidComObjectException) { return failed; }
    }

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(ref Guid type, out IEnumMoniker? enumerator, int flags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Struct)] out object value, IntPtr errorLog);
    }

    [ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMCameraControl
    {
        [PreserveSig] int GetRange(int property, out int min, out int max, out int step, out int defaultValue, out int flags);
        [PreserveSig] int Set(int property, int value, int flags);
        [PreserveSig] int Get(int property, out int value, out int flags);
    }
}

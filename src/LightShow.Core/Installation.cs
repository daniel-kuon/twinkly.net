using System.Numerics;

namespace LightShow.Core;

/// <summary>Identifies an LED by device and index on that device — never by a global index.</summary>
public readonly record struct LedRef(string DeviceId, int LocalIndex);

public enum LedStatus { Measured, Uncertain, Interpolated, Manual }

public sealed class Led
{
    public LedRef Ref;
    /// <summary>Meters, +Y up, origin at tree base center. Wall mode: z = 0.</summary>
    public Vector3 Position;
    public LedStatus Status;
    public float Confidence;
    public int Observations;
}

public enum ScanMode { Tree3D, Wall2D }

/// <param name="Timing">How fast the controller takes frames, from the frame-rate test; null = not measured (no limit).</param>
/// <param name="Output">Whether uniform frames may use the device's solid-color path.</param>
public sealed record DeviceInfo(string Id, string Driver, string Address, string Name, int PixelCount, ColorFormat Format,
    FrameCostModel? Timing = null, OutputMode Output = OutputMode.Auto);

/// <summary>Camera facts found by the scan, kept so later stops (e.g. a verification stop) can be checked against the
/// stored positions. Only valid for images of the same size taken with the same lens.</summary>
/// <param name="FocalPixels">Focal length in pixels.</param>
/// <param name="K1">Radial lens distortion: pixel = FocalPixels · (1 + K1·r²) · (x, y), r² = x² + y² in normalized image coordinates.</param>
/// <param name="StopCount">Camera stops the positions were computed from.</param>
public sealed record ScanCalibration(double FocalPixels, double K1, int ImageWidth, int ImageHeight, int StopCount);

public sealed class Installation
{
    /// <summary>File format version, for migrating files saved by older releases. Files without it count as 1.</summary>
    public int Version = CurrentVersion;
    /// <summary>The newest file format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;
    /// <summary>What the user calls it, e.g. "Christmas tree".</summary>
    public string Name { get; set; } = "Installation";
    public List<DeviceInfo> Devices = [];
    /// <summary>Named sub-groups of this installation's devices (e.g. "left side"): group name → device ids.</summary>
    public Dictionary<string, List<string>> DeviceGroups { get; set; } = new();
    /// <summary>Chain order: device by device, local index ascending.</summary>
    public List<Led> Leds = [];
    public ScanMode Mode;
    public float Height = 2.0f;
    /// <summary>Null until scanned in 3D (wall mode has no camera model).</summary>
    public ScanCalibration? Calibration;
    /// <summary>The devices changed since the positions were found, so they no longer describe the whole installation.
    /// Whoever changes <see cref="Devices"/> sets it; a scan that completes successfully clears it. Files saved before
    /// this existed read as false.</summary>
    public bool NeedsRescan { get; set; }

    /// <summary>All LEDs of all devices in chain order, at the origin, marked <see cref="LedStatus.Uncertain"/>.</summary>
    public static Installation CreateUnscanned(IEnumerable<DeviceInfo> devices)
    {
        var inst = new Installation { Devices = [.. devices] };
        foreach (var d in inst.Devices)
            for (int i = 0; i < d.PixelCount; i++)
                inst.Leds.Add(new Led { Ref = new LedRef(d.Id, i), Status = LedStatus.Uncertain });
        return inst;
    }
}

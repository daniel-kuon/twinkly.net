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

public sealed record DeviceInfo(string Id, string Driver, string Address, string Name, int PixelCount, ColorFormat Format);

public sealed class Installation
{
    /// <summary>File format version, for migrating files saved by older releases. Files without it count as 1.</summary>
    public int Version = 1;
    public List<DeviceInfo> Devices = [];
    /// <summary>Chain order: device by device, local index ascending.</summary>
    public List<Led> Leds = [];
    public ScanMode Mode;
    public float Height = 2.0f;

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

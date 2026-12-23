namespace LightShow.Core;

/// <summary>A device that can show one color on all LEDs much cheaper than a full frame (Twinkly: color mode).</summary>
public interface ISolidColorOutput
{
    Task SetSolidColorAsync(Rgb color, CancellationToken ct = default);
}

/// <summary>A device whose login another client can take away (Twinkly: the phone app) and that logs in again by
/// itself when it notices.</summary>
public interface ILoginRecovery
{
    /// <summary>Raised (on any thread) after the device had lost its login and got a new one.</summary>
    event Action? LoginRenewed;
}

/// <summary>How <see cref="DeviceOutput"/> sends uniform frames: <see cref="Auto"/> uses the device's solid-color path
/// when it has one, <see cref="FramesOnly"/> always sends real-time frames.</summary>
public enum OutputMode { Auto, FramesOnly }

/// <summary>
/// How long a controller needs before it can take the next frame: <c>BaseMs + PerChangedLedMs × changed LEDs</c> for a
/// real-time frame, <see cref="SolidColorMs"/> for a solid color, plus <see cref="ModeSwitchMs"/> when the send switches
/// between the two paths. Measured per device with the frame-rate test (<see cref="FrameRateProbe"/>, <see cref="Fit"/>).
/// </summary>
public sealed record FrameCostModel(double BaseMs, double PerChangedLedMs, double SolidColorMs, double ModeSwitchMs)
{
    /// <summary>No waiting at all: every frame is sent as soon as the one before it is out.</summary>
    public static readonly FrameCostModel Unlimited = new(0, 0, 0, 0);

    public double FrameMs(int changedLeds) => BaseMs + PerChangedLedMs * changedLeds;

    /// <summary>Fits the model to what the user saw: for each change level the highest frame rate that still looked right.</summary>
    /// <param name="frameSamples">Least squares on <c>ms = 1000 / fps</c>, with Base and PerChangedLed kept at or above zero.
    /// Samples at one change level only give a flat model (Base = their mean); none give zero.</param>
    /// <param name="solidMaxGoodFps">Highest good rate of solid-color flashes; null = not measured (no limit).</param>
    /// <exception cref="ArgumentOutOfRangeException">A frame rate is not a positive finite number.</exception>
    public static FrameCostModel Fit(IReadOnlyList<(int ChangedLeds, double MaxGoodFps)> frameSamples, double? solidMaxGoodFps, double modeSwitchMs = 0)
    {
        static double Ms(double fps, string paramName) => double.IsFinite(fps) && fps > 0
            ? 1000 / fps
            : throw new ArgumentOutOfRangeException(paramName, fps, "Frame rates must be positive and finite.");

        double n = frameSamples.Count, sx = 0, sy = 0, sxx = 0, sxy = 0;
        foreach (var (x, fps) in frameSamples)
        {
            double y = Ms(fps, nameof(frameSamples));
            sx += x; sy += y; sxx += (double)x * x; sxy += x * y;
        }

        double baseMs = 0, perLed = 0;
        if (n > 0)
        {
            double spread = n * sxx - sx * sx;
            perLed = spread > 0 ? (n * sxy - sx * sy) / spread : 0;
            baseMs = (sy - perLed * sx) / n;
            if (perLed < 0) (baseMs, perLed) = (sy / n, 0);        // best flat line
            else if (baseMs < 0) (baseMs, perLed) = (0, sxy / sxx); // best line through the origin
        }
        return new FrameCostModel(baseMs, perLed, solidMaxGoodFps is { } s ? Ms(s, nameof(solidMaxGoodFps)) : 0, modeSwitchMs);
    }
}

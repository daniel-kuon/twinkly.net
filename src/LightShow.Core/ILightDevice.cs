namespace LightShow.Core;

/// <param name="MaxFps">The rate the device reports for itself; may be fractional (Twinkly: the measured gestalt
/// rate, e.g. 14.87). Movie uploads may need a whole rate, see <see cref="ILightDevice.UploadMovieAsync"/>.</param>
public sealed record DeviceCapabilities(bool Realtime, bool MovieUpload, int MovieCapacityFrames, double MaxFps);

/// <summary>A brand-neutral light device. Frames are linear <see cref="Rgb"/>, one entry per pixel in local index order.</summary>
/// <remarks>Calls must not overlap. While a <see cref="FrameRouter"/> (or <see cref="DeviceOutput"/>) sends to the device,
/// stop it first (<see cref="FrameRouter.StopAsync"/>) before calling <see cref="UploadMovieAsync"/>,
/// <see cref="PlayMovieAsync"/> or <see cref="SetOffAsync"/>: otherwise its next frame switches the device back.</remarks>
public interface ILightDevice : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    int PixelCount { get; }
    ColorFormat ColorFormat { get; }
    DeviceCapabilities Capabilities { get; }
    /// <summary>The controller's firmware version, if the driver knows it. As the controller sent it: clip it before showing.</summary>
    string? Firmware => null;
    /// <summary>One line (at most 120 characters) when the driver does not know this firmware; null if it does.</summary>
    string? FirmwareNote => null;

    Task ConnectAsync(CancellationToken ct = default);
    /// <summary>
    /// Shows one frame now. Implementations must finish using <paramref name="frame"/> before the returned task
    /// completes and must not keep a reference to it: callers reuse the buffer for the next frame.
    /// <para>
    /// A real-time device may fall back to what it did before (its own movie, off) when frames stop coming.
    /// To hold a picture, keep sending it: callers must send frames continuously, also while nothing changes.
    /// </para>
    /// </summary>
    Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default);
    /// <param name="fps">Some devices only play whole frame rates and reject others with an <see cref="ArgumentException"/>.</param>
    Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default);
    Task PlayMovieAsync(CancellationToken ct = default);
    Task SetOffAsync(CancellationToken ct = default);
}

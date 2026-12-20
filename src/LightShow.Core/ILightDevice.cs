namespace LightShow.Core;

/// <param name="MaxFps">The rate the device reports for itself; may be fractional (Twinkly: the measured gestalt
/// rate, e.g. 14.87). Movie uploads may need a whole rate, see <see cref="ILightDevice.UploadMovieAsync"/>.</param>
public sealed record DeviceCapabilities(bool Realtime, bool MovieUpload, int MovieCapacityFrames, double MaxFps);

/// <summary>A brand-neutral light device. Frames are linear <see cref="Rgb"/>, one entry per pixel in local index order.</summary>
public interface ILightDevice : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    int PixelCount { get; }
    ColorFormat ColorFormat { get; }
    DeviceCapabilities Capabilities { get; }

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

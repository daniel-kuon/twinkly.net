namespace LightShow.Core;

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
    Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default);
    Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default);
    Task PlayMovieAsync(CancellationToken ct = default);
    Task SetOffAsync(CancellationToken ct = default);
}

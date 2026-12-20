namespace LightShow.Core;

/// <summary>In-memory device that records what it is sent. For tests and previews.</summary>
public sealed class VirtualDevice(string id, int pixelCount, ColorFormat format = ColorFormat.Rgb) : ILightDevice
{
    public string Id => id;
    public string Name => id;
    public int PixelCount => pixelCount;
    public ColorFormat ColorFormat => format;
    public DeviceCapabilities Capabilities { get; } = new(Realtime: true, MovieUpload: true, MovieCapacityFrames: int.MaxValue, MaxFps: 60);

    public List<Rgb[]> SentFrames { get; } = [];
    public IReadOnlyList<Rgb[]>? UploadedMovie { get; private set; }

    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
    {
        SentFrames.Add(frame.ToArray());
        return Task.CompletedTask;
    }

    public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default)
    {
        UploadedMovie = frames;
        return Task.CompletedTask;
    }

    public Task PlayMovieAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task SetOffAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

namespace LightShow.Core;

/// <summary>A movie stored on a device, as the device lists it.</summary>
/// <param name="MovieId">What the device knows the movie by; pass it to <see cref="IMovieStorage.DownloadMovieAsync"/>.</param>
/// <param name="ByteFormat">The device's own name for the per-LED byte layout of the stored frames (Twinkly: "rgb_raw", "aww_raw", ...).</param>
public sealed record DeviceMovieInfo(string MovieId, string Name, int Fps, int LedsPerFrame, int FrameCount, string ByteFormat);

/// <param name="RawFrames">The frames exactly as the device stores them, frame after frame. Never re-encoded, so they
/// can be uploaded again unchanged.</param>
public sealed record DownloadedMovie(DeviceMovieInfo Info, byte[] RawFrames);

/// <summary>Reads the movies stored on a device. Read-only: nothing here changes the device.</summary>
public interface IMovieStorage
{
    Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default);

    /// <returns>Null if the device's firmware cannot export this movie.</returns>
    Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default);
}

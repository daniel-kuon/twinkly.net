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

/// <summary>Room for movies on a device.</summary>
/// <param name="FreeFrames">Frames (at the device's own pixel count) that still fit.</param>
/// <param name="MovieCount">Movies stored now.</param>
/// <param name="MaxMovies">Most movies the device keeps.</param>
public sealed record MovieSpace(int FreeFrames, int MovieCount, int MaxMovies);

/// <summary>A device that keeps several movies. Unlike <see cref="IMovieStorage"/>, this changes the device.</summary>
public interface IMovieLibrary
{
    /// <summary>The name <see cref="ILightDevice.UploadMovieAsync"/> gives the next movie.</summary>
    string UploadName { get; set; }

    Task<MovieSpace> GetMovieSpaceAsync(CancellationToken ct = default);

    /// <summary>Deletes every movie on the device, also those made with other apps. Cannot be undone.</summary>
    Task DeleteAllMoviesAsync(CancellationToken ct = default);
}

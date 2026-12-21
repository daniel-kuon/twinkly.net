using LightShow.Scanning;

namespace LightShow.App.Platform;

/// <summary>A camera that delivers grayscale frames. Registered by the platform head (desktop: FlashCap).</summary>
public interface ICameraSource
{
    /// <summary>Names of the cameras found now; the index is what <see cref="StartAsync"/> takes.</summary>
    IReadOnlyList<string> ListCameras();
    /// <summary>Starts (or restarts) capturing from the camera with this index.</summary>
    Task StartAsync(int cameraIndex, CancellationToken ct = default);
    Task StopAsync();
    bool IsRunning { get; }
    /// <summary>The running camera's manual exposure range in its own steps (lower = darker), or null if it cannot be set.</summary>
    (int Min, int Max)? ExposureRange { get; }
    /// <summary>Fixes the exposure of the running camera; null hands it back to the camera's automatic.
    /// For a scan the picture should be dark enough that only the lights stand out.</summary>
    /// <returns>False if the camera did not take it.</returns>
    bool SetExposure(int? value);
    /// <summary>The first frame that arrives after this call.</summary>
    Task<GrayImage> NextFrameAsync(CancellationToken ct = default);
    /// <summary>Every frame, raised on the camera's own thread.</summary>
    event Action<GrayImage>? FrameArrived;
}

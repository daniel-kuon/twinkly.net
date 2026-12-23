using LightShow.Scanning;

namespace LightShow.App.Platform;

/// <summary>A camera that delivers grayscale frames. Registered by the platform head (desktop: FlashCap).</summary>
public interface ICameraSource
{
    /// <summary>Names of the cameras found now; the index is what <see cref="StartAsync"/> takes.</summary>
    IReadOnlyList<string> ListCameras();
    /// <summary>Asks the user for the right to use the camera, where the platform wants that (Android), and waits for
    /// the answer. Called before <see cref="StartAsync"/>, outside its time limit.</summary>
    /// <exception cref="InvalidOperationException">The user said no.</exception>
    Task EnsurePermissionAsync(CancellationToken ct = default) => Task.CompletedTask;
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
    /// <summary>Freezes exposure, white balance and focus of the running camera at what they are now, so the picture does
    /// not change while the lights blink. Called while the lights are on. Stays until <see cref="UnlockExposureAndWhiteBalance"/>, <see cref="SetExposure"/>(null)
    /// or the next start.</summary>
    /// <returns>False if the camera cannot do it (the scan goes on anyway).</returns>
    bool LockExposureAndWhiteBalance();
    /// <summary>Hands back to the camera's automatic what <see cref="LockExposureAndWhiteBalance"/> froze. An exposure fixed
    /// with <see cref="SetExposure"/> stays. Does nothing on a camera that locks nothing or is not running.</summary>
    void UnlockExposureAndWhiteBalance() { }
    /// <summary>Clockwise degrees (0, 90, 180, 270) by which the latest frame was turned from the sensor's picture to stand
    /// upright. Frames are delivered already turned; a phone held differently delivers a different size.</summary>
    int Orientation { get; }
    /// <summary>The first frame that arrives after this call.</summary>
    Task<GrayImage> NextFrameAsync(CancellationToken ct = default);
    /// <summary>The frames to show, in colour (<see cref="GrayImage.Bgra"/>) where the camera has it, raised on the camera's
    /// own thread. A source may leave some out; <see cref="NextFrameAsync"/> gives every one, gray only.</summary>
    event Action<GrayImage>? FrameArrived;
}

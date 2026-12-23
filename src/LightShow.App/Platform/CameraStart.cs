namespace LightShow.App.Platform;

/// <summary>The one way a screen starts the camera: asks for permission, starts it and waits for its first picture.</summary>
internal static class CameraStart
{
    /// <summary>Returns with the camera running. If anything goes wrong (or it is cancelled) the camera is stopped again:
    /// a camera nobody uses must not stay on.</summary>
    /// <exception cref="InvalidOperationException">No permission, or it delivers no pictures.</exception>
    public static async Task OpenAsync(this ICameraSource camera, int index, TimeSpan limit, CancellationToken ct)
    {
        await camera.EnsurePermissionAsync(ct); // the user may take longer over that than a camera gets to open
        try
        {
            // On its own thread and with a time limit: a webcam that hangs while opening must not hang the screen.
            await Task.Run(() => camera.StartAsync(index, ct), ct).WaitAsync(limit, ct);
            await camera.NextFrameAsync(ct).WaitAsync(limit, ct);
        }
        catch (Exception e)
        {
            var stop = Task.Run(async () => { try { await camera.StopAsync(); } catch (Exception) { /* nothing more to free */ } }, CancellationToken.None);
            if (e is TimeoutException) // it is stuck, stopping may be too: not waited for
                throw new InvalidOperationException("The camera is not delivering frames. Unplug it and plug it in again (or pick another camera), then try again.");
            try { await stop.WaitAsync(limit, CancellationToken.None); }
            catch (TimeoutException) { /* it goes on stopping */ }
            throw;
        }
    }
}

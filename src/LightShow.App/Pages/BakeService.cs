using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>A connected device of the installation being baked, and the room it has for a movie.</summary>
public sealed record DeviceRoom(DeviceInfo Info, ILightDevice Device, MovieSpace Space)
{
    /// <summary>The fastest movie the device plays well: its own frame rate and, if the frame-rate test was run, what
    /// that measured for a frame that changes every LED.</summary>
    public double FpsCap
    {
        get
        {
            double cap = Device.Capabilities.MaxFps > 0 ? Device.Capabilities.MaxFps : double.MaxValue;
            if (Info.Timing?.FrameMs(Info.PixelCount) is > 0 and var ms) cap = Math.Min(cap, 1000 / ms);
            return cap;
        }
    }

    public string Text =>
        $"{Info.Name}: room for {Space.FreeFrames} frames" +
        (Space.MaxMovies < int.MaxValue ? $", {Space.MovieCount} of {Space.MaxMovies} movies stored" : "") +
        (FpsCap < double.MaxValue ? $", up to {Math.Floor(FpsCap + 1e-9):0} frames per second." : ".");
}

/// <summary>Renders a stretch of a show and stores it on the installation's devices as a movie that plays without the
/// app (and without music). Every movie is saved to the workspace's movie backup before it is sent: the devices cannot
/// give a stored movie back. Movies are never deleted here except by <see cref="ClearAllMoviesAsync"/>.</summary>
public sealed class BakeService(Workspace workspace, DeviceSession session, OutputEngine output)
{
    /// <summary>The scene as a timeline of <paramref name="seconds"/>, for <see cref="Baker"/>.</summary>
    public static Timeline TimelineOf(Scene scene, double seconds) => new()
    {
        Name = scene.Name,
        Length = seconds,
        Tracks =
        [
            .. scene.Layers.Where(l => l.Enabled).Select(l => new Track
            {
                Blend = l.Blend, Opacity = l.Opacity, Mask = l.Mask, Priority = l.Priority,
                Clips = [new Clip { Start = 0, Duration = seconds, Content = l.Content, Endless = true }],
            }),
        ],
    };

    /// <summary>Whole frames per second for all devices: the slowest of what the user asked for and what each device
    /// plays (<see cref="DeviceRoom.FpsCap"/>), rounded down; at least 1.</summary>
    public static int Fps(double wanted, IEnumerable<DeviceRoom> rooms) =>
        (int)Math.Clamp(Math.Floor(Math.Min(wanted, rooms.Select(r => r.FpsCap).DefaultIfEmpty(wanted).Min()) + 1e-9), 1, 1000);

    /// <summary>As <see cref="Baker.Render"/> counts them.</summary>
    public static int FrameCount(double from, double to, double fps) => Math.Max(0, (int)Math.Ceiling((to - from) * fps - 1e-6));

    /// <summary>Room a device needs on top of the movie's own frames: a TWS400 (fw 2.11.0) took 41 frames of room for a
    /// 36-frame movie. A tenth, at least 6 frames. A guess from that one measurement; adjust here.</summary>
    public static int Reserve(int frames) => Math.Max(6, (int)Math.Ceiling(frames * 0.1));

    /// <summary>Why the movie cannot be stored on every device, or null if it can.</summary>
    public static string? Problem(double from, double to, int fps, IReadOnlyList<DeviceRoom> rooms)
    {
        int frames = FrameCount(from, to, fps);
        if (frames == 0) return "Nothing to bake: the stretch has no length.";
        const string clear = "LightShow never deletes movies by itself; 'Clear all movies' makes room, but deletes every movie on the device.";
        foreach (var r in rooms)
        {
            if (!r.Device.Capabilities.MovieUpload) return $"'{r.Info.Name}' cannot store movies.";
            if (r.Space.MovieCount >= r.Space.MaxMovies)
                return $"'{r.Info.Name}' already holds {r.Space.MovieCount} movies, as many as it can. {clear}";
            if (frames + Reserve(frames) > r.Space.FreeFrames)
                return $"{to - from:0.##} s at {fps} frames per second is {frames} frames and needs room for {frames + Reserve(frames)} " +
                       $"(devices use some on top), but '{r.Info.Name}' has room for only {r.Space.FreeFrames}. Make it shorter or slower. {clear}";
        }
        return null;
    }

    /// <summary>Stops the live output and takes the session's hardware lease for a job on the devices (check, bake,
    /// clear, backup): hold it until the job is done, also when the Bake screen is left meanwhile.</summary>
    /// <exception cref="InvalidOperationException">Something else is using the lights.</exception>
    public async Task<IDisposable> AcquireAsync(CancellationToken ct = default)
    {
        await output.StopAsync();
        return await session.AcquireAsync("Bake", ct, "cancel it on the Bake screen, or wait until it is done");
    }

    /// <summary>Stops the live output (lights off), connects the installation's devices and asks each for its room.</summary>
    /// <exception cref="InvalidOperationException">The installation has no LEDs or a device does not match it.</exception>
    /// <remarks>Also throws what connecting a device throws; all devices must answer.</remarks>
    public async Task<IReadOnlyList<DeviceRoom>> ConnectAsync(Installation inst, CancellationToken ct = default)
    {
        await output.StopAsync(); // device calls must not overlap, and its next frame would end the movie
        if (inst.Leds.Count == 0) throw new InvalidOperationException("The installation has no LEDs.");
        var devices = await session.ConnectAsync(inst, ct);
        var rooms = new List<DeviceRoom>();
        foreach (var info in inst.Devices)
        {
            var device = devices[info.Id];
            var space = device is IMovieLibrary library
                ? await library.GetMovieSpaceAsync(ct)
                : new MovieSpace(device.Capabilities.MovieCapacityFrames, 0, int.MaxValue);
            rooms.Add(new DeviceRoom(info, device, space));
        }
        return rooms;
    }

    /// <summary>Renders <paramref name="timeline"/> from <paramref name="from"/> to <paramref name="to"/> seconds and, per
    /// device: saves the movie to the backup, uploads it. Then starts it on all devices.</summary>
    /// <param name="show">Where the timeline's groups are looked up.</param>
    /// <param name="wantedFps">See <see cref="Fps"/> for what is used.</param>
    /// <param name="progress">What is being done and how far it is, 0..1.</param>
    /// <returns>What was done, for the user.</returns>
    /// <exception cref="InvalidOperationException">The movie does not fit (<see cref="Problem"/>; nothing was sent), or a
    /// device did not take it. The message says which devices already have the movie; none was started.</exception>
    /// <exception cref="IOException">The backup could not be written (e.g. a running backup holds its folder): the
    /// movie concerned was not uploaded, and none was started. Try again.</exception>
    /// <exception cref="OperationCanceledException">Cancelled. Devices that already had their movie keep it; none was started.</exception>
    // ponytail: with several controllers each plays its own copy (same frame count and rate) and they drift apart over
    // time. Twinkly's master/slave sync is not set up: its calls are not verified on this firmware.
    public async Task<string> BakeAsync(Installation inst, Show show, Timeline timeline, double from, double to, double wantedFps,
        string name, Action<string, double>? progress = null, CancellationToken ct = default)
    {
        progress?.Invoke("Connecting…", 0);
        var rooms = await ConnectAsync(inst, ct);
        int fps = Fps(wantedFps, rooms);
        if (Problem(from, to, fps, rooms) is { } problem) throw new InvalidOperationException(problem);

        progress?.Invoke("Rendering…", 0.1);
        // ponytail: the render cannot be cancelled half-way; a movie is a few thousand frames at most.
        var movies = await Task.Run(() =>
        {
            var frames = Baker.Render(new ShowRenderer(show, LedGeometry.From(inst)), timeline, from, to, fps, inst, rooms.Min(r => r.Space.FreeFrames));
            return rooms.ToDictionary(r => r.Info.Id, r =>
            {
                var movie = frames[r.Info.Id];
                int frameBytes = r.Device.PixelCount * ColorEncoder.BytesPerLed(r.Device.ColorFormat);
                var raw = new byte[movie.Count * frameBytes];
                for (int f = 0; f < movie.Count; f++)
                    ColorEncoder.Encode(movie[f], r.Device.ColorFormat, raw.AsSpan(f * frameBytes, frameBytes));
                return (Frames: movie, Raw: raw);
            });
        }, ct);

        var backup = new MovieBackup(workspace.BackupFolder);
        var stored = new List<string>();
        // The devices are only started when all of them have the movie.
        string Stopped() => (stored.Count > 0 ? $" Already stored on {string.Join(", ", stored)}, which keep it." : "") + " No device was started.";
        for (int i = 0; i < rooms.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (info, device, space) = rooms[i];
            var (movie, raw) = movies[info.Id];
            progress?.Invoke($"Saving a backup, then uploading to '{info.Name}'…", 0.2 + 0.7 * i / rooms.Count);

            // Always before the upload: afterwards there is nothing to back up from.
            try
            {
                await backup.RecordUploadAsync(info, new DownloadedMovie(
                    new DeviceMovieInfo("", name, fps, device.PixelCount, movie.Count, $"{device.ColorFormat.ToString().ToLowerInvariant()}_raw"), raw), ct);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new IOException($"The backup of the movie for '{info.Name}' could not be saved, so it was not uploaded. Try again. {e.Message}{Stopped()}", e);
            }

            if (device is IMovieLibrary library) library.UploadName = name;
            try { await device.UploadMovieAsync(movie, fps, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                string left = "";
                try
                {
                    if (device is IMovieLibrary l && (await l.GetMovieSpaceAsync(ct)).MovieCount > space.MovieCount)
                        left = " The refused upload left an empty movie on the device; it can only be removed together with all the others ('Clear all movies').";
                }
                catch (Exception) when (!ct.IsCancellationRequested) { } // the device does not answer: nothing more to tell
                throw new InvalidOperationException($"The backup of '{name}' is saved, but '{info.Name}' did not take the movie: {e.Message}{left}{Stopped()}", e);
            }
            stored.Add($"'{info.Name}'");
        }

        progress?.Invoke("Starting the movie…", 0.95);
        foreach (var r in rooms) await r.Device.PlayMovieAsync(ct);
        return $"'{name}' ({movies.Values.First().Frames.Count} frames at {fps} frames per second) is stored and playing on " +
               string.Join(", ", rooms.Select(r => $"'{r.Info.Name}'")) + "." +
               (rooms.Count > 1 ? " Each device loops its own copy: they start together but are not synchronized and may drift apart." : "");
    }

    /// <summary>Deletes ALL movies on the installation's devices, also those made with other apps. Only on the user's
    /// explicit, confirmed request.</summary>
    public async Task<string> ClearAllMoviesAsync(Installation inst, CancellationToken ct = default)
    {
        var lines = new List<string>();
        foreach (var r in await ConnectAsync(inst, ct))
        {
            if (r.Device is not IMovieLibrary library) lines.Add($"'{r.Info.Name}' has no movie list to clear.");
            else
                try
                {
                    await library.DeleteAllMoviesAsync(ct);
                    lines.Add($"All movies on '{r.Info.Name}' were deleted.");
                }
                catch (Exception e) when (!ct.IsCancellationRequested) { lines.Add($"'{r.Info.Name}': {e.Message}"); }
        }
        return string.Join("\n", lines);
    }
}

using System.Diagnostics;
using System.Net.Sockets;
using LightShow.Core;
using Microsoft.Extensions.Logging;

namespace LightShow.Twinkly;

/// <summary>
/// Driver for one Twinkly controller. Property values are placeholders until <see cref="ConnectAsync"/> has run.
/// Not thread-safe: do not overlap calls.
/// </summary>
/// <param name="address">IP address or host name.</param>
/// <param name="http">Not disposed by this class.</param>
public sealed class TwinklyDevice(string address, HttpClient http, ILogger<TwinklyDevice>? log = null) : ILightDevice, IMovieStorage
{
    // xled-docs: the device leaves rt mode "after a period with no UDP datagrams" (length undocumented).
    // After a gap this long we switch to rt again before sending. Tune here if frames vanish after pauses.
    private static readonly TimeSpan RealtimeIdleLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TokenRenewMargin = TimeSpan.FromMinutes(1);

    private readonly string _address = address;
    private readonly TwinklyApi _api = new(address, http);
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork);
    private ProtocolProfile _profile = TwinklyProtocol.ForFirmware("");
    private byte[] _frameBytes = [];
    private bool _connected;
    private bool _realtime;
    private long _lastFrameAt;

    public string Id { get; private set; } = address;
    public string Name { get; private set; } = address;
    public int PixelCount { get; private set; }
    public ColorFormat ColorFormat { get; private set; }
    public DeviceCapabilities Capabilities { get; private set; } = new(Realtime: true, MovieUpload: true, MovieCapacityFrames: 0, MaxFps: 0);

    /// <summary>
    /// Minimum time between two real-time frames; <see cref="SendFrameAsync"/> waits to keep it. Zero (default) = no pacing.
    /// Raise it if the device flickers or drops frames.
    /// </summary>
    public TimeSpan MinFrameInterval { get; set; }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await _api.LoginAsync(ct);
        var gestalt = await _api.GetGestaltAsync(ct);
        var firmware = await _api.GetFirmwareVersionAsync(ct);

        ColorFormat = gestalt.LedProfile.ToUpperInvariant() switch
        {
            "RGB" => ColorFormat.Rgb,
            "RGBW" => ColorFormat.Rgbw,
            "AWW" => ColorFormat.Aww,
            var other => throw new NotSupportedException($"Unknown Twinkly led_profile '{other}'."),
        };
        Id = gestalt.Mac;
        Name = gestalt.DeviceName;
        PixelCount = gestalt.NumberOfLed;
        Capabilities = new(Realtime: true, MovieUpload: true, gestalt.MovieCapacity, gestalt.FrameRate);
        _profile = TwinklyProtocol.ForFirmware(firmware.Version);
        _frameBytes = new byte[PixelCount * ColorEncoder.BytesPerLed(ColorFormat)];
        _udp.Connect(_address, TwinklyUdp.Port);
        _realtime = false; // a reconnect must switch to rt again
        _lastFrameAt = 0;
        _connected = true;

        if (!TwinklyProtocol.IsKnown(firmware.Version))
            log?.LogWarning("Twinkly {Name} at {Address} runs firmware {Firmware}, which this driver does not know. " +
                            "Talking to it like the newest known firmware (real-time protocol v{UdpVersion}, movie list: {NewMovieApi}); frames or movies may not arrive.",
                Name, _address, firmware.Version, _profile.RealtimeUdpVersion, _profile.NewMovieApi);

        log?.LogInformation("Connected to Twinkly {Name} ({Id}) at {Address}: {PixelCount} LEDs, {ColorFormat}, firmware {Firmware}",
            Name, Id, _address, PixelCount, ColorFormat, firmware.Version);
    }

    public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
    {
        if (!_connected)
            return Task.FromException(NotConnected());
        if (frame.Length != PixelCount)
            return Task.FromException(new ArgumentException($"Frame has {frame.Length} colors, device has {PixelCount} LEDs.", nameof(frame)));

        // Encoded before the first await: the caller's memory is not touched after this line.
        ColorEncoder.Encode(frame.Span, ColorFormat, _frameBytes);
        return SendRawFrameAsync(_frameBytes, ct);
    }

    /// <summary>Sends one frame of already encoded wire bytes (PixelCount × bytes per LED).</summary>
    internal async Task SendRawFrameAsync(ReadOnlyMemory<byte> frameBytes, CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();
        if (frameBytes.Length != _frameBytes.Length)
            throw new ArgumentException($"Frame has {frameBytes.Length} bytes, device needs {_frameBytes.Length}.", nameof(frameBytes));

        var wait = MinFrameInterval - Stopwatch.GetElapsedTime(_lastFrameAt);
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, ct);

        // ponytail: a login by another client (e.g. the Twinkly app) invalidates our token and UDP gives no error,
        // so frames are then dropped silently until the token is renewed. Poll led/mode over HTTP if that bites.
        bool renew = DateTime.UtcNow >= _api.TokenExpiresUtc - TokenRenewMargin;
        if (renew)
            await _api.LoginAsync(ct);
        if (renew || !_realtime || Stopwatch.GetElapsedTime(_lastFrameAt) > RealtimeIdleLimit)
        {
            await _api.SetModeAsync("rt", ct);
            _realtime = true;
        }

        foreach (var packet in TwinklyUdp.BuildPackets(_profile.RealtimeUdpVersion, _api.TokenBytes, frameBytes.Span, PixelCount))
            await _udp.SendAsync(packet, ct);
        _lastFrameAt = Stopwatch.GetTimestamp();
    }

    /// <summary>Stores the movie on the device and selects it; <see cref="PlayMovieAsync"/> starts it.</summary>
    /// <param name="fps">Firmware with the movie list (2.5.6 and later) only takes whole frames per second. Older firmware
    /// takes a whole number of milliseconds per frame, to which 1000 / fps is rounded.</param>
    /// <exception cref="ArgumentException"><paramref name="fps"/> is not a whole number and the firmware needs one.</exception>
    public async Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();
        if (_profile.NewMovieApi && !(Math.Abs(fps - Math.Round(fps)) < 1e-6))
            throw new ArgumentException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Device '{Name}' plays movies at whole frames per second only, not {fps}. Render the movie at a whole frame rate."), nameof(fps));
        if (frames.Count > Capabilities.MovieCapacityFrames)
            throw new InvalidOperationException($"Movie has {frames.Count} frames, device '{Name}' holds at most {Capabilities.MovieCapacityFrames}.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);

        int frameSize = _frameBytes.Length;
        var movie = new byte[frames.Count * frameSize];
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].Length != PixelCount)
                throw new ArgumentException($"Frame {i} has {frames[i].Length} colors, device has {PixelCount} LEDs.", nameof(frames));
            ColorEncoder.Encode(frames[i], ColorFormat, movie.AsSpan(i * frameSize, frameSize));
        }

        if (_profile.NewMovieApi)
        {
            // ponytail: every upload adds an entry and nothing is ever deleted, so the device's movie list fills up
            // (then movies/new fails with a device error code). Deleting needs DELETE /movies, which also wipes the
            // user's own movies; decide on that with the user before adding it.
            var entry = await _api.PostAsync<MovieReply>("movies/new", new
            {
                Name = "LightShow",
                UniqueId = Guid.NewGuid().ToString().ToUpperInvariant(),
                // xled-docs lists rgb_raw for 3-byte (family F) and rgbw_raw for 4-byte devices; AWW is 3-byte.
                DescriptorType = ColorFormat == ColorFormat.Rgbw ? "rgbw_raw" : "rgb_raw",
                LedsPerFrame = PixelCount,
                FramesNumber = frames.Count,
                Fps = Math.Max(1, (int)Math.Round(fps)),
            }, ct);
            await _api.PostBytesAsync<Reply>("movies/full", movie, ct);
            await _api.PostAsync<Reply>("movies/current", new { entry.Id }, ct);
        }
        else
        {
            await _api.PostBytesAsync<Reply>("led/movie/full", movie, ct);
            await _api.PostAsync<Reply>("led/movie/config", new
            {
                FrameDelay = (int)Math.Round(1000 / fps),
                LedsNumber = PixelCount,
                FramesNumber = frames.Count,
            }, ct);
        }
    }

    /// <summary>The movies stored on the device. Only reads (GET); changes nothing on the device.</summary>
    /// <remarks><see cref="DeviceMovieInfo.MovieId"/> is the movie's <c>unique_id</c>: it stays the same when the device
    /// renumbers its list. Firmware without the movie list (before 2.5.6) holds one unnamed movie, listed as "current".</remarks>
    public async Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();

        if (_profile.NewMovieApi)
        {
            var list = await _api.GetAsync<MoviesReply>("movies", ct);
            return [.. list.Movies.Select(m => new DeviceMovieInfo(m.UniqueId, m.Name, m.Fps, m.LedsPerFrame, m.FramesNumber, m.DescriptorType))];
        }

        // Unverified on old firmware (none at hand); the reply shape is the one fw 2.11.0 gives for the same call.
        var config = await _api.GetAsync<MovieConfigReply>("led/movie/config", ct);
        if (config.FramesNumber <= 0)
            return [];
        int fps = Math.Max(1, (int)Math.Round(1000.0 / Math.Max(1, config.FrameDelay)));
        return [new DeviceMovieInfo("current", "current", fps, config.LedsNumber, config.FramesNumber, $"{ColorFormat.ToString().ToLowerInvariant()}_raw")];
    }

    /// <summary>Always null: Twinkly firmware has no call that gives stored movie frames back.</summary>
    /// <remarks>
    /// Checked on a TWS400GOP2 with firmware 2.11.0 (2026-12-20) and against xled-docs: movie frames can only be sent
    /// (POST <c>movies/full</c>, <c>led/movie/full</c>). GET <c>movies/full</c>, <c>movies/{id}</c> and the like answer
    /// 404 with code 1101; GET <c>led/movie/full</c> answers <c>{"frames_number":0,"code":1000}</c> without frames.
    /// If a firmware ever exports movies, download here; the backup then picks them up unchanged.
    /// </remarks>
    public Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default) =>
        _connected ? Task.FromResult<DownloadedMovie?>(null) : Task.FromException<DownloadedMovie?>(NotConnected());

    public Task PlayMovieAsync(CancellationToken ct = default) => LeaveRealtimeAsync("movie", ct);

    public Task SetOffAsync(CancellationToken ct = default) => LeaveRealtimeAsync("off", ct);

    private Task LeaveRealtimeAsync(string mode, CancellationToken ct)
    {
        if (!_connected)
            return Task.FromException(NotConnected());
        _realtime = false;
        return _api.SetModeAsync(mode, ct);
    }

    private InvalidOperationException NotConnected() => new($"Twinkly device at {_address} is not connected; call ConnectAsync first.");

    public ValueTask DisposeAsync()
    {
        _udp.Dispose();
        return ValueTask.CompletedTask;
    }
}

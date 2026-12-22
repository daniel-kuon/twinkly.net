using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using LightShow.Core;
using Microsoft.Extensions.Logging;

namespace LightShow.Twinkly;

/// <summary>
/// Driver for one Twinkly controller. Property values are placeholders until <see cref="ConnectAsync"/> has run.
/// Not thread-safe: do not overlap calls. While a <see cref="FrameRouter"/> sends frames to this device, stop it
/// (<see cref="FrameRouter.StopAsync"/>) before <see cref="SetOffAsync"/>, <see cref="PlayMovieAsync"/> or
/// <see cref="UploadMovieAsync"/>: its next frame or keep-alive would overlap the call and switch back to rt mode.
/// </summary>
/// <param name="address">IP address or host name.</param>
/// <param name="http">Not disposed by this class.</param>
public sealed partial class TwinklyDevice(string address, HttpClient http, ILogger<TwinklyDevice>? log = null) : ILightDevice, IMovieStorage, IMovieLibrary, ISolidColorOutput, ILoginRecovery
{
    // xled-docs: the device leaves rt mode "after a period with no UDP datagrams" (length undocumented).
    // After a gap this long we switch to rt again before sending. Tune here if frames vanish after pauses.
    private static readonly TimeSpan RealtimeIdleLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TokenRenewMargin = TimeSpan.FromMinutes(1);
    /// <summary>What real-time protocol v3 can address: 256 fragments of 900 bytes, 3 bytes per LED.</summary>
    private const int MaxLeds = 76_800;

    [GeneratedRegex("^[0-9a-f]{2}(:[0-9a-f]{2}){5}$")]
    private static partial Regex MacPattern();

    private readonly string _address = address;
    private readonly TwinklyApi _api = new(address, http);
    private readonly UdpClient _udp = new(AddressFamily.InterNetwork);
    private ProtocolProfile _profile = TwinklyProtocol.ForFirmware("");
    private byte[] _frameBytes = [];
    private bool _connected;
    private string? _mode; // the led/mode this driver set last; null = unknown, set it again
    private long _lastFrameAt;
    private long _modeAt; // when led/mode was last set

    public string Id { get; private set; } = address;
    public string Name { get; private set; } = address;
    public int PixelCount { get; private set; }
    public ColorFormat ColorFormat { get; private set; }
    /// <summary><see cref="DeviceCapabilities.MaxFps"/> is the gestalt's <c>frame_rate</c>: the rate the controller measured
    /// for itself, usually fractional (e.g. 14.87). Movie uploads need a whole rate — round down for <see cref="UploadMovieAsync"/>.</summary>
    public DeviceCapabilities Capabilities { get; private set; } = new(Realtime: true, MovieUpload: true, MovieCapacityFrames: 0, MaxFps: 0);
    /// <summary>The <c>fw/version</c> answer as the controller sent it; null until <see cref="ConnectAsync"/> has run.</summary>
    public string? Firmware { get; private set; }
    /// <summary>Set when <see cref="TwinklyProtocol.IsKnown"/> says no: the driver then only guesses how to talk to it.</summary>
    public string? FirmwareNote { get; private set; }

    /// <summary>
    /// Minimum time between two real-time frames; <see cref="SendFrameAsync"/> waits to keep it. Zero (default) = no pacing.
    /// Raise it if the device flickers or drops frames.
    /// </summary>
    public TimeSpan MinFrameInterval { get; set; }

    /// <summary>
    /// While frames flow, <c>led/mode rt</c> is set again over HTTP this often. Real-time frames travel by UDP, which
    /// gives no error: when another client (the Twinkly phone app) logs in, the token in the packets is dead and the
    /// frames are dropped silently. The HTTP call notices (401), logs in again and raises <see cref="LoginRenewed"/>,
    /// so the lights come back within this time. Each call costs one round trip; raise it if that shows as a stutter.
    /// </summary>
    public TimeSpan RealtimeRefresh { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The login had been taken by another client and was renewed.</summary>
    public event Action? LoginRenewed
    {
        add => _api.LoginRenewed += value;
        remove => _api.LoginRenewed -= value;
    }

    /// <summary>Logs in and reads what the device is. What it answers is not trusted: the name becomes one line of at
    /// most 64 characters (the address when nothing is left), the id is the MAC only when it looks like one (else the
    /// address), and a negative movie capacity or frame rate counts as 0.</summary>
    /// <exception cref="InvalidDataException">The device reports fewer than 0 or more than 76 800 LEDs.</exception>
    /// <exception cref="NotSupportedException">An unknown LED profile, or firmware 1.x with more than 255 LEDs: its
    /// real-time packets carry the LED count in one byte.</exception>
    /// <exception cref="SocketException">The host name has no IPv4 address.</exception>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await _api.LoginAsync(ct);
        var gestalt = await _api.GetGestaltAsync(ct);
        var firmware = await _api.GetFirmwareVersionAsync(ct);

        // Everything is checked before any of it is kept: a refused device leaves this object as it was.
        var format = (gestalt.LedProfile ?? "").ToUpperInvariant() switch
        {
            "RGB" => ColorFormat.Rgb,
            "RGBW" => ColorFormat.Rgbw,
            "AWW" => ColorFormat.Aww,
            var other => throw new NotSupportedException($"Unknown Twinkly led_profile '{NetText.OneLine(other, 20)}'."),
        };
        string name = NetText.OneLine(gestalt.DeviceName, 64).Trim();
        if (name.Length == 0) name = _address;
        string mac = (gestalt.Mac ?? "").ToLowerInvariant();
        string version = firmware.Version ?? "";
        var profile = TwinklyProtocol.ForFirmware(version);
        if (gestalt.NumberOfLed is < 0 or > MaxLeds)
            throw new InvalidDataException($"'{name}' reports {gestalt.NumberOfLed} LEDs; a Twinkly device has 0 to {MaxLeds}.");
        if (profile.RealtimeUdpVersion == 1 && gestalt.NumberOfLed > byte.MaxValue)
            throw new NotSupportedException($"'{name}': firmware {NetText.OneLine(version, 20)} sends live frames to at most 255 LEDs; it has {gestalt.NumberOfLed}. Update its firmware.");
        // Resolved here and not by UdpClient.Connect(string): that one blocks the caller and cannot be cancelled.
        var addresses = await Dns.GetHostAddressesAsync(_address, AddressFamily.InterNetwork, ct);
        if (addresses.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        ColorFormat = format;
        Id = mac.Length == 17 && MacPattern().IsMatch(mac) ? mac : _address; // the length: $ also matches before a final line break
        Name = name;
        PixelCount = gestalt.NumberOfLed;
        Capabilities = new(Realtime: true, MovieUpload: true, Math.Max(0, gestalt.MovieCapacity), Math.Max(0, gestalt.FrameRate));
        _profile = profile;
        Firmware = version;
        // The version comes from the network: 20 characters of it, on one line.
        FirmwareNote = TwinklyProtocol.IsKnown(version) ? null
            : $"Firmware {NetText.OneLine(version, 20)} is new to LightShow: frames or movies may not arrive.";
        _frameBytes = new byte[PixelCount * ColorEncoder.BytesPerLed(ColorFormat)];
        _udp.Connect(new IPEndPoint(addresses[0], TwinklyUdp.Port));
        _mode = null; // a reconnect must set the mode again
        _lastFrameAt = 0;
        _connected = true;

        if (FirmwareNote != null)
            log?.LogWarning("Twinkly {Name} at {Address} runs firmware {Firmware}, which this driver does not know. " +
                            "Talking to it like the newest known firmware (real-time protocol v{UdpVersion}, movie list: {NewMovieApi}); frames or movies may not arrive.",
                Name, _address, version, _profile.RealtimeUdpVersion, _profile.NewMovieApi);

        log?.LogInformation("Connected to Twinkly {Name} ({Id}) at {Address}: {PixelCount} LEDs, {ColorFormat}, firmware {Firmware}",
            Name, Id, _address, PixelCount, ColorFormat, version);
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

        bool renew = DateTime.UtcNow >= _api.TokenExpiresUtc - TokenRenewMargin;
        if (renew)
            await _api.LoginAsync(ct);
        // Also every RealtimeRefresh: that is how a login taken by another client is noticed and renewed.
        if (renew || _mode != "rt" || Stopwatch.GetElapsedTime(_lastFrameAt) > RealtimeIdleLimit || Stopwatch.GetElapsedTime(_modeAt) > RealtimeRefresh)
            await SetModeAsync("rt", ct);

        foreach (var packet in TwinklyUdp.BuildPackets(_profile.RealtimeUdpVersion, _api.TokenBytes, frameBytes.Span, PixelCount))
            await _udp.SendAsync(packet, ct);
        _lastFrameAt = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Shows one color on all LEDs through color mode (<c>led/color</c>), which costs the controller far less than a
    /// real-time frame. Enters color mode on the first call; the next <see cref="SendFrameAsync"/> switches back to rt.
    /// </summary>
    /// <remarks>The color goes through <see cref="ColorEncoder"/> like a frame. RGB: red/green/blue. RGBW: plus white.
    /// AWW: the amber, warm and cold bytes travel as red, green and blue, as in the old client (unverified on hardware).</remarks>
    public async Task SetSolidColorAsync(Rgb color, CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();

        Span<byte> wire = stackalloc byte[ColorEncoder.BytesPerLed(ColorFormat)];
        ColorEncoder.Encode([color], ColorFormat, wire);
        object body = ColorFormat == ColorFormat.Rgbw
            ? new { Red = wire[1], Green = wire[2], Blue = wire[3], White = wire[0] } // wire order is W,R,G,B
            : new { Red = wire[0], Green = wire[1], Blue = wire[2] };

        if (_mode != "color")
            await SetModeAsync("color", ct);
        await _api.PostAsync<Reply>("led/color", body, ct);
    }

    private async Task SetModeAsync(string mode, CancellationToken ct)
    {
        _mode = null; // unknown if the call fails half-way
        await _api.SetModeAsync(mode, ct);
        _mode = mode;
        _modeAt = Stopwatch.GetTimestamp();
    }

    /// <summary>Stores the movie on the device and selects it; <see cref="PlayMovieAsync"/> starts it.</summary>
    /// <param name="fps">Firmware with the movie list (2.5.6 and later) only takes whole frames per second. Older firmware
    /// takes a whole number of milliseconds per frame, to which 1000 / fps is rounded.</param>
    /// <exception cref="ArgumentException"><paramref name="fps"/> is not a whole number and the firmware needs one.</exception>
    /// <exception cref="ArgumentException"><paramref name="frames"/> is empty: an empty movie would still take one
    /// of the device's movie slots.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fps"/> is NaN, infinite, zero or negative.</exception>
    public async Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();
        if (frames.Count == 0)
            throw new ArgumentException("A movie needs at least one frame.", nameof(frames));
        if (!double.IsFinite(fps))
            throw new ArgumentOutOfRangeException(nameof(fps), fps, "Frames per second must be a finite number.");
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
            // Every upload adds an entry and nothing is deleted here, so the device's movie list fills up (then
            // movies/new fails with a device error code). Callers check GetMovieSpaceAsync first; only the user
            // makes room, with DeleteAllMoviesAsync.
            var entry = await _api.PostAsync<MovieReply>("movies/new", new
            {
                Name = UploadName,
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

    public string UploadName { get; set; } = "LightShow";

    /// <summary>Free frames, movie count and the most movies, from GET <c>movies</c>. Firmware without the movie list
    /// holds one movie that every upload replaces: all of its capacity counts as free.</summary>
    public async Task<MovieSpace> GetMovieSpaceAsync(CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();
        if (!_profile.NewMovieApi)
            return new MovieSpace(Capabilities.MovieCapacityFrames, 0, 1);
        var list = await _api.GetAsync<MoviesReply>("movies", ct);
        return new MovieSpace(Math.Max(0, list.AvailableFrames), list.Movies.Count, Math.Max(0, list.Max));
    }

    /// <summary>Switches the device off and deletes ALL its movies (DELETE <c>movies</c>, xled-docs "Delete movies"),
    /// also the ones made in the Twinkly app. The firmware has no call that deletes a single movie.</summary>
    /// <remarks>Not run against real hardware yet (it would wipe the user's movies); the call is the documented one.</remarks>
    /// <exception cref="NotSupportedException">Firmware without the movie list (before 2.5.6).</exception>
    public async Task DeleteAllMoviesAsync(CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();
        if (!_profile.NewMovieApi)
            throw new NotSupportedException($"Device '{Name}' keeps a single movie, which the next upload replaces; there is nothing to clear.");
        await SetModeAsync("off", ct); // not while one of them plays
        await _api.DeleteAsync<Reply>("movies", ct);
    }

    /// <summary>The movies stored on the device. Only reads (GET); changes nothing on the device.</summary>
    /// <remarks>What the device says is not trusted: names, ids and formats come as one line of at most 64 characters,
    /// negative counts as 0 and a frame rate as at most 1000.
    /// <see cref="DeviceMovieInfo.MovieId"/> is the movie's <c>unique_id</c>: it stays the same when the device
    /// renumbers its list. A movie without one is listed under its numeric <c>id</c>. Firmware without the movie list (before 2.5.6) holds one unnamed movie, listed as "current".</remarks>
    public async Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default)
    {
        if (!_connected)
            throw NotConnected();

        if (_profile.NewMovieApi)
        {
            var list = await _api.GetAsync<MoviesReply>("movies", ct);
            return [.. list.Movies.Select(m => new DeviceMovieInfo(
                string.IsNullOrEmpty(m.UniqueId) ? m.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : NetText.OneLine(m.UniqueId, 64),
                NetText.OneLine(m.Name, 64), Math.Clamp(m.Fps, 0, 1000), Math.Max(0, m.LedsPerFrame), Math.Max(0, m.FramesNumber), NetText.OneLine(m.DescriptorType, 64)))];
        }

        // Unverified on old firmware (none at hand); the reply shape is the one fw 2.11.0 gives for the same call.
        var config = await _api.GetAsync<MovieConfigReply>("led/movie/config", ct);
        if (config.FramesNumber <= 0)
            return [];
        int fps = Math.Max(1, (int)Math.Round(1000.0 / Math.Max(1, config.FrameDelay)));
        return [new DeviceMovieInfo("current", "current", fps, Math.Max(0, config.LedsNumber), config.FramesNumber, $"{ColorFormat.ToString().ToLowerInvariant()}_raw")];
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

    public Task PlayMovieAsync(CancellationToken ct = default) =>
        _connected ? SetModeAsync("movie", ct) : Task.FromException(NotConnected());

    public Task SetOffAsync(CancellationToken ct = default) =>
        _connected ? SetModeAsync("off", ct) : Task.FromException(NotConnected());

    private InvalidOperationException NotConnected() => new($"Twinkly device at {_address} is not connected; call ConnectAsync first.");

    public ValueTask DisposeAsync()
    {
        _udp.Dispose();
        return ValueTask.CompletedTask;
    }
}

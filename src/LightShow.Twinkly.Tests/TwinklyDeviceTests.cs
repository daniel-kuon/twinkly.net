using System.Net;
using System.Text;
using LightShow.Core;

namespace LightShow.Twinkly.Tests;

public class TwinklyDeviceTests
{
    // Recorded from the real device (TWS400GOP2, fw 2.11.0).
    private const string Gestalt = """{"product_name":"Twinkly","hardware_version":"307","bytes_per_led":3,"hw_id":"daebbc","flash_size":64,"led_type":11,"product_code":"TWS400GOP2","fw_family":"F","device_name":"Buro aww","uptime":"17822059","mac":"44:17:93:da:eb:bd","uuid":"6DB7763B-0FE1-43C1-902C-ADE626403EA5","max_supported_led":510,"number_of_led":400,"led_profile":"AWW","frame_rate":14.87,"measured_frame_rate":15.15,"movie_capacity":3382,"max_movies":55,"wire_type":1,"compatibility_mode":"enabled","copyright":"LEDWORKS 2021","code":1000}""";
    private const string Version = """{"version":"2.11.0","code":1000}""";
    private const string Ok = """{"code":1000}""";

    /// <summary>Serves the recorded JSON; issues tokens "AAAAAAAAAAE=", "AAAAAAAAAAI=", ... and can reject the first N gestalt calls with 401.</summary>
    private sealed class FakeTwinkly : HttpMessageHandler
    {
        public List<(string Path, string? Token, byte[] Body)> Requests { get; } = [];
        public int Logins => Requests.Count(r => r.Path == "/xled/v1/login");
        public int GestaltUnauthorized { get; set; }
        /// <summary>Reject the next N led/mode calls with 401, as after another client logged in.</summary>
        public int ModeUnauthorized { get; set; }
        public string Firmware { get; set; } = "2.11.0";
        public string LedProfile { get; set; } = "AWW";
        public string? Mac { get; set; }
        public string? DeviceName { get; set; }
        public int? Leds { get; set; }
        /// <summary>The gestalt's headers arrive, its body never does.</summary>
        public bool StallGestaltBody { get; set; }
        /// <summary>Applied to the gestalt JSON last.</summary>
        public Func<string, string>? EditGestalt { get; set; }

        private string GestaltJson()
        {
            string json = Gestalt.Replace("\"AWW\"", $"\"{LedProfile}\"");
            if (Mac != null) json = json.Replace("\"mac\":\"44:17:93:da:eb:bd\"", $"\"mac\":{System.Text.Json.JsonSerializer.Serialize(Mac)}");
            if (DeviceName != null) json = json.Replace("\"device_name\":\"Buro aww\"", $"\"device_name\":{System.Text.Json.JsonSerializer.Serialize(DeviceName)}");
            if (Leds != null) json = json.Replace("\"number_of_led\":400", $"\"number_of_led\":{Leds}");
            return EditGestalt?.Invoke(json) ?? json;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            string? token = request.Headers.TryGetValues("X-Auth-Token", out var v) ? v.Single() : null;
            // The real device answers bodies without Content-Length (chunked) with code 1106.
            Assert.True(request.Content is null || request.Content.Headers.ContentLength is not null, $"{path} sent without Content-Length");
            Requests.Add((path, token, request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct)));

            if (path == "/xled/v1/gestalt" && GestaltUnauthorized-- > 0)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (path == "/xled/v1/led/mode" && ModeUnauthorized-- > 0)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            if (path == "/xled/v1/gestalt" && StallGestaltBody)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) };

            string json = path switch
            {
                "/xled/v1/login" => $$"""{"authentication_token":"{{Convert.ToBase64String([0, 0, 0, 0, 0, 0, 0, (byte)Logins])}}","authentication_token_expires_in":14400,"challenge-response":"abc","code":1000}""",
                "/xled/v1/gestalt" => GestaltJson(),
                "/xled/v1/fw/version" => Version.Replace("2.11.0", Firmware),
                "/xled/v1/movies/new" => """{"id":3,"code":1000}""",
                _ => Ok,
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>A reply body that never comes; reading ends only with the token.</summary>
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_reply_whose_body_never_comes_times_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var http = new HttpClient(new FakeTwinkly { StallGestaltBody = true }) { Timeout = TimeSpan.FromMilliseconds(200) };
        await using var device = new TwinklyDevice("192.0.2.1", http);

        var e = await Assert.ThrowsAsync<TimeoutException>(() => device.ConnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Contains("gestalt", e.Message);

        // The caller's own cancellation stays a cancellation.
        http = new HttpClient(new FakeTwinkly { StallGestaltBody = true }) { Timeout = Timeout.InfiniteTimeSpan };
        await using var other = new TwinklyDevice("192.0.2.1", http);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancel.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.ConnectAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    private static async Task<(TwinklyDevice Device, FakeTwinkly Fake)> ConnectAsync(int gestaltUnauthorized = 0)
    {
        var fake = new FakeTwinkly { GestaltUnauthorized = gestaltUnauthorized };
        var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        return (device, fake);
    }

    [Fact]
    public async Task While_frames_flow_rt_mode_is_set_again_and_a_login_taken_by_another_client_is_renewed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (device, fake) = await ConnectAsync();
        int renewed = 0;
        device.LoginRenewed += () => renewed++;
        var frame = new Rgb[400];
        List<string?> ModeTokens() => [.. fake.Requests.Where(r => r.Path == "/xled/v1/led/mode").Select(r => r.Token)];

        device.RealtimeRefresh = TimeSpan.FromHours(1);
        await device.SendFrameAsync(frame, ct);
        await device.SendFrameAsync(frame, ct);
        Assert.Equal(["AAAAAAAAAAE="], ModeTokens()); // within the refresh time: frames only

        device.RealtimeRefresh = TimeSpan.Zero; // the refresh is due
        await device.SendFrameAsync(frame, ct);
        Assert.Equal(2, ModeTokens().Count);
        Assert.Equal((1, 0), (fake.Logins, renewed));

        // The Twinkly app logs in: our token is dead. The next refresh is refused, logs in again and goes through.
        fake.ModeUnauthorized = 1;
        await device.SendFrameAsync(frame, ct);
        Assert.Equal((2, 1), (fake.Logins, renewed));
        Assert.Equal(["AAAAAAAAAAE=", "AAAAAAAAAAE=", "AAAAAAAAAAE=", "AAAAAAAAAAI="], ModeTokens());
    }

    [Fact]
    public async Task Connect_ReadsGestalt()
    {
        var (device, fake) = await ConnectAsync();

        Assert.Equal("44:17:93:da:eb:bd", device.Id);
        Assert.Equal("Buro aww", device.Name);
        Assert.Equal(400, device.PixelCount);
        Assert.Equal(ColorFormat.Aww, device.ColorFormat);
        Assert.Equal(new DeviceCapabilities(Realtime: true, MovieUpload: true, MovieCapacityFrames: 3382, MaxFps: 14.87), device.Capabilities);

        // Login is unauthenticated, verify carries the fresh token and echoes the challenge response.
        Assert.Equal(1, fake.Logins);
        var verify = fake.Requests.Single(r => r.Path == "/xled/v1/verify");
        Assert.Equal("AAAAAAAAAAE=", verify.Token);
        Assert.Contains("\"challenge-response\":\"abc\"", Encoding.UTF8.GetString(verify.Body));
    }

    [Fact]
    public async Task Connect_Reauthenticates_On401()
    {
        var (device, fake) = await ConnectAsync(gestaltUnauthorized: 1);

        Assert.Equal(400, device.PixelCount);
        Assert.Equal(2, fake.Logins);
        Assert.Equal(["AAAAAAAAAAE=", "AAAAAAAAAAI="], fake.Requests.Where(r => r.Path == "/xled/v1/gestalt").Select(r => r.Token));
    }

    [Fact]
    public async Task Connect_GivesUpAfterOneReauthentication()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => ConnectAsync(gestaltUnauthorized: 2));
    }

    [Fact]
    public async Task UploadMovie_TooManyFrames_Throws()
    {
        var (device, fake) = await ConnectAsync();
        int before = fake.Requests.Count;
        var frames = Enumerable.Repeat(new Rgb[400], 3383).ToArray();

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.UploadMovieAsync(frames, 10, TestContext.Current.CancellationToken));
        Assert.Equal(before, fake.Requests.Count);
    }

    [Fact]
    public async Task UploadMovie_NewApi_CreatesEntryUploadsAndSelectsIt()
    {
        var (device, fake) = await ConnectAsync();
        int before = fake.Requests.Count;
        Rgb[][] frames = [new Rgb[400], new Rgb[400]];

        await device.UploadMovieAsync(frames, 10, TestContext.Current.CancellationToken);

        var sent = fake.Requests.Skip(before).ToArray();
        Assert.Equal(["/xled/v1/movies/new", "/xled/v1/movies/full", "/xled/v1/movies/current"], sent.Select(r => r.Path));
        string entry = Encoding.UTF8.GetString(sent[0].Body);
        Assert.Contains("\"leds_per_frame\":400", entry);
        Assert.Contains("\"frames_number\":2", entry);
        Assert.Contains("\"fps\":10", entry);
        Assert.Equal(2 * 400 * 3, sent[1].Body.Length);
        Assert.Equal("""{"id":3}""", Encoding.UTF8.GetString(sent[2].Body));
    }

    [Fact]
    public async Task SendFrame_WrongLength_Throws()
    {
        var (device, _) = await ConnectAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => device.SendFrameAsync(new Rgb[399], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SendFrame_BeforeConnect_Throws()
    {
        var fake = new FakeTwinkly();
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => device.SendFrameAsync(new Rgb[400], TestContext.Current.CancellationToken));
        Assert.Contains("not connected", e.Message);
        Assert.Empty(fake.Requests);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<TwinklyDevice>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((level, formatter(state, exception)));
    }

    [Theory]
    [InlineData("2.11.0", false)]
    [InlineData("3.0.0", true)]
    [InlineData("garbage-version-that-is-far-too-long-to-show", true)]
    public async Task Connect_reports_the_firmware_and_a_note_only_for_an_unknown_one(string version, bool note)
    {
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(new FakeTwinkly { Firmware = version }));
        Assert.Null(device.Firmware); // not known before connecting
        await device.ConnectAsync(TestContext.Current.CancellationToken);

        Assert.Equal(version, device.Firmware);
        Assert.Equal(note, device.FirmwareNote != null);
        Assert.True((device.FirmwareNote?.Length ?? 0) <= 120);
        if (note)
            Assert.Equal($"Firmware {version[..Math.Min(20, version.Length)]} is new to LightShow: frames or movies may not arrive.", device.FirmwareNote);
    }

    [Fact]
    public async Task Connect_keeps_line_breaks_of_the_firmware_out_of_the_note_and_a_known_firmware_clears_it()
    {
        var fake = new FakeTwinkly { Firmware = "9\\n9" }; // JSON \n: a line break in the version
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Firmware 9 9 is new to LightShow: frames or movies may not arrive.", device.FirmwareNote);

        fake.Firmware = "8\\u202e8\\u2028" + new string('x', 16) + "\\ud83c\\udf84"; // turns the reading direction, a line separator, a pair at the cut
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.Equal($"Firmware 8 8 {new string('x', 16)} is new to LightShow: frames or movies may not arrive.", device.FirmwareNote);

        fake.Firmware = "2.11.0"; // updated or downgraded meanwhile
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.Equal("2.11.0", device.Firmware);
        Assert.Null(device.FirmwareNote);
    }

    [Theory]
    [InlineData("2.11.0", false)]    // our real device
    [InlineData("1.99.24", false)]
    [InlineData("2.4.6", false)]
    [InlineData("2.4.10", true)]     // between the documented v2 and v3 firmwares
    [InlineData("2.8.3-rc1", true)]  // not a version number
    [InlineData("3.0.0", true)]      // newer than anything documented
    public async Task Connect_UnknownFirmware_LogsAWarning(string firmware, bool warns)
    {
        var log = new CapturingLogger();
        // Firmware 1.x is refused with the recorded 400 LEDs.
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(new FakeTwinkly { Firmware = firmware, Leds = firmware.StartsWith('1') ? 200 : null }), log);
        await device.ConnectAsync(TestContext.Current.CancellationToken);

        var warnings = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).ToArray();
        Assert.Equal(warns ? 1 : 0, warnings.Length);
        if (warns) Assert.Contains(firmware, warnings[0].Message);
    }

    [Fact]
    public async Task UploadMovie_NewApi_NonIntegerFps_Throws()
    {
        var (device, fake) = await ConnectAsync();
        int before = fake.Requests.Count;

        var e = await Assert.ThrowsAsync<ArgumentException>(() => device.UploadMovieAsync([new Rgb[400]], 14.87, TestContext.Current.CancellationToken));
        Assert.Contains("14.87", e.Message);
        Assert.Equal(before, fake.Requests.Count);
    }

    [Fact]
    public async Task UploadMovie_OldApi_TurnsFpsIntoAFrameDelay()
    {
        var fake = new FakeTwinkly { Firmware = "2.4.14" };
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        await device.ConnectAsync(TestContext.Current.CancellationToken);

        await device.UploadMovieAsync([new Rgb[400]], 12.5, TestContext.Current.CancellationToken);

        var config = fake.Requests.Single(r => r.Path == "/xled/v1/led/movie/config");
        Assert.Contains("\"frame_delay\":80", Encoding.UTF8.GetString(config.Body));
    }

    [Fact]
    public async Task UploadPlayOff_BeforeConnect_Throw()
    {
        var fake = new FakeTwinkly();
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        var ct = TestContext.Current.CancellationToken;

        foreach (var call in new Func<Task>[] { () => device.UploadMovieAsync([new Rgb[400]], 10, ct), () => device.PlayMovieAsync(ct), () => device.SetOffAsync(ct) })
        {
            var e = await Assert.ThrowsAsync<InvalidOperationException>(call);
            Assert.Contains("not connected", e.Message);
        }
        Assert.Empty(fake.Requests);
    }

    private static string[] Sent(FakeTwinkly fake, int from) =>
        [.. fake.Requests.Skip(from).Select(r => $"{r.Path["/xled/v1/".Length..]} {Encoding.UTF8.GetString(r.Body)}")];

    [Fact]
    public async Task SetSolidColor_Aww_EntersColorModeOnce_ThenPostsAmberWarmCold()
    {
        var (device, fake) = await ConnectAsync();
        int before = fake.Requests.Count;
        var ct = TestContext.Current.CancellationToken;
        var mixed = new Rgb(1f, 0.6f, 0.2f);
        var wire = new byte[3];
        ColorEncoder.Encode([mixed], ColorFormat.Aww, wire); // amber, warm, cold (ColorEncoder.AwwOrder)

        await device.SetSolidColorAsync(new Rgb(1f, 0f, 0f), ct);
        await device.SetSolidColorAsync(mixed, ct);
        await device.SetSolidColorAsync(Rgb.Black, ct);

        // As in the old client's SetAwwColorRequest: the three AWW bytes travel as red, green, blue.
        Assert.Equal(3, wire.Distinct().Count());
        Assert.Equal(
        [
            """led/mode {"mode":"color"}""",
            """led/color {"red":255,"green":0,"blue":0}""",
            $$"""led/color {"red":{{wire[0]}},"green":{{wire[1]}},"blue":{{wire[2]}}}""",
            """led/color {"red":0,"green":0,"blue":0}""",
        ], Sent(fake, before));
    }

    [Theory]
    [InlineData("RGB", """led/color {"red":255,"green":128,"blue":0}""")]
    [InlineData("RGBW", """led/color {"red":204,"green":102,"blue":0,"white":51}""")]
    public async Task SetSolidColor_RgbAndRgbw_PostTheirChannels(string profile, string expected)
    {
        var fake = new FakeTwinkly { LedProfile = profile };
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        int before = fake.Requests.Count;

        await device.SetSolidColorAsync(profile == "RGB" ? new Rgb(1f, 0.5f, 0f) : new Rgb(1.2f, 0.6f, 0.2f), TestContext.Current.CancellationToken);

        Assert.Equal(["""led/mode {"mode":"color"}""", expected], Sent(fake, before));
    }

    [Fact]
    public async Task SolidColorAndFrames_SwitchModeOnlyWhenThePathChanges()
    {
        var fake = new FakeTwinkly();
        await using var device = new TwinklyDevice("127.0.0.1", new HttpClient(fake)); // frames go to a closed local UDP port
        var ct = TestContext.Current.CancellationToken;
        await device.ConnectAsync(ct);
        int before = fake.Requests.Count;

        await device.SetSolidColorAsync(Rgb.White, ct);
        await device.SendFrameAsync(new Rgb[400], ct);
        await device.SendFrameAsync(new Rgb[400], ct);
        await device.SetSolidColorAsync(Rgb.White, ct);
        await device.SetOffAsync(ct);
        await device.SetSolidColorAsync(Rgb.White, ct);

        Assert.Equal(["led/mode", "led/color", "led/mode", "led/mode", "led/color", "led/mode", "led/mode", "led/color"],
            Sent(fake, before).Select(r => r.Split(' ')[0]));
        Assert.Equal(["color", "rt", "color", "off", "color"],
            Sent(fake, before).Where(r => r.StartsWith("led/mode")).Select(r => r.Split('"')[3]));
    }

    [Fact]
    public async Task SetSolidColor_BeforeConnect_Throws()
    {
        var fake = new FakeTwinkly();
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => device.SetSolidColorAsync(Rgb.White, TestContext.Current.CancellationToken));
        Assert.Contains("not connected", e.Message);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task UploadMovie_NotFiniteFps_Throws(double fps)
    {
        foreach (string firmware in new[] { "2.11.0", "2.4.14" }) // movie list and frame-delay firmware
        {
            var fake = new FakeTwinkly { Firmware = firmware };
            await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
            await device.ConnectAsync(TestContext.Current.CancellationToken);
            int before = fake.Requests.Count;

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.UploadMovieAsync([new Rgb[400]], fps, TestContext.Current.CancellationToken));
            Assert.Equal(before, fake.Requests.Count);
        }
    }

    [Fact]
    public void Discovery_ParsesReply()
    {
        byte[] reply = [63, 178, 168, 192, (byte)'O', (byte)'K', .. "Twinkly_DAEBBD"u8, 0];

        var from = IPAddress.Parse("192.168.178.63");
        Assert.True(TwinklyDiscovery.TryParseReply(reply, from, out var device));
        Assert.Equal(new DiscoveredDevice("twinkly", "192.168.178.63", "Twinkly_DAEBBD"), device);
        Assert.False(TwinklyDiscovery.TryParseReply([1, 2, 3, 4, (byte)'N', (byte)'O', 0], IPAddress.Parse("4.3.2.1"), out _));
        Assert.False(TwinklyDiscovery.TryParseReply([1, 2], from, out _));
    }

    [Fact]
    public void Discovery_ignores_a_reply_naming_another_host_and_clips_the_name()
    {
        byte[] reply = [63, 178, 168, 192, (byte)'O', (byte)'K', .. "Twinkly_DAEBBD"u8, 0];
        Assert.False(TwinklyDiscovery.TryParseReply(reply, IPAddress.Parse("192.168.178.99"), out _));
        Assert.False(TwinklyDiscovery.TryParseReply(reply, IPAddress.Parse("fe80::1"), out _));
        Assert.True(TwinklyDiscovery.TryParseReply(reply, IPAddress.Parse("::ffff:192.168.178.63"), out var mapped)); // the same host, as a dual-mode socket names it
        Assert.Equal("192.168.178.63", mapped.Address);

        byte[] loud = [63, 178, 168, 192, (byte)'O', (byte)'K', .. Encoding.UTF8.GetBytes("N\n" + new string('n', 200)), 0];
        Assert.True(TwinklyDiscovery.TryParseReply(loud, IPAddress.Parse("192.168.178.63"), out var device));
        Assert.DoesNotContain('\n', device.Name);
        Assert.True(device.Name.Length <= 64);
        Assert.StartsWith("N n", device.Name);
    }

    private static async Task<TwinklyDevice> ConnectAsync(FakeTwinkly fake, string address = "192.0.2.1")
    {
        var device = new TwinklyDevice(address, new HttpClient(fake));
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        return device;
    }

    [Fact]
    public async Task Connect_cleans_the_name_and_refuses_an_absurd_led_count()
    {
        string name = "a\u202Eb\n" + new string('x', 10000);
        await using var device = await ConnectAsync(new FakeTwinkly { DeviceName = name });
        Assert.DoesNotContain('\n', device.Name);
        Assert.DoesNotContain('\u202E', device.Name);
        Assert.True(device.Name.Length <= 64);
        Assert.StartsWith("a b x", device.Name);

        await Assert.ThrowsAsync<InvalidDataException>(() => ConnectAsync(new FakeTwinkly { Leds = int.MaxValue }));
        await Assert.ThrowsAsync<InvalidDataException>(() => ConnectAsync(new FakeTwinkly { Leds = -1 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => ConnectAsync(new FakeTwinkly { Leds = 76801 }));

        await using var none = await ConnectAsync(new FakeTwinkly { Leds = 0 });
        Assert.Equal(0, none.PixelCount);
        await using var most = await ConnectAsync(new FakeTwinkly { Leds = 76800 });
        Assert.Equal(76800, most.PixelCount);
    }

    [Fact]
    public async Task Connect_brings_a_negative_capacity_and_frame_rate_to_zero()
    {
        var fake = new FakeTwinkly { EditGestalt = json => json.Replace("\"movie_capacity\":3382", "\"movie_capacity\":-5").Replace("\"frame_rate\":14.87", "\"frame_rate\":-1.5") };
        await using var device = await ConnectAsync(fake);
        Assert.Equal(new DeviceCapabilities(Realtime: true, MovieUpload: true, MovieCapacityFrames: 0, MaxFps: 0), device.Capabilities);
    }

    [Fact]
    public async Task Connect_keeps_a_mac_id_and_falls_back_to_the_address_otherwise()
    {
        await using var upper = await ConnectAsync(new FakeTwinkly { Mac = "44:17:93:DA:EB:BD" });
        Assert.Equal("44:17:93:da:eb:bd", upper.Id);

        foreach (string mac in new[] { "x\ny", "", "44:17:93:da:eb:bd\n", "44:17:93:da:eb", "44:17:93:da:eb:bd:01" })
        {
            await using var device = await ConnectAsync(new FakeTwinkly { Mac = mac });
            Assert.Equal("192.0.2.1", device.Id);
        }
    }

    [Fact]
    public async Task A_name_of_only_control_characters_falls_back_to_the_address()
    {
        await using var device = await ConnectAsync(new FakeTwinkly { DeviceName = "\u0007\u202E\n" });
        Assert.Equal("192.0.2.1", device.Name);
    }

    [Fact]
    public async Task A_reply_over_one_megabyte_is_refused()
    {
        var fake = new FakeTwinkly { EditGestalt = json => json + new string(' ', 2 << 20) };
        await Assert.ThrowsAsync<HttpRequestException>(() => ConnectAsync(fake));
    }

    [Fact]
    public async Task Firmware_1_with_more_than_255_leds_is_refused_at_connect()
    {
        var ct = TestContext.Current.CancellationToken;
        var e = await Assert.ThrowsAsync<NotSupportedException>(() => ConnectAsync(new FakeTwinkly { Firmware = "1.99.0", Leds = 300 }));
        Assert.Equal("'Buro aww': firmware 1.99.0 sends live frames to at most 255 LEDs; it has 300. Update its firmware.", e.Message);

        // Refused before it counts as connected.
        var refused = new TwinklyDevice("127.0.0.1", new HttpClient(new FakeTwinkly { Firmware = "1.99.0", Leds = 256 }));
        await Assert.ThrowsAsync<NotSupportedException>(() => refused.ConnectAsync(ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => refused.SendFrameAsync(new Rgb[256], ct));

        var fake = new FakeTwinkly { Firmware = "1.99.0", Leds = 200 };
        await using var device = await ConnectAsync(fake, "127.0.0.1"); // frames go to a closed local UDP port
        await device.SendFrameAsync(new Rgb[200], ct);
        Assert.Contains(fake.Requests, r => r.Path == "/xled/v1/led/mode");
    }

    [Fact]
    public async Task Connect_resolves_a_host_name()
    {
        var fake = new FakeTwinkly();
        await using var device = await ConnectAsync(fake, "localhost");
        await device.SendFrameAsync(new Rgb[400], TestContext.Current.CancellationToken); // to a closed local UDP port
        Assert.Equal(400, device.PixelCount);
        Assert.All(fake.Requests, r => Assert.StartsWith("/xled/v1/", r.Path));
    }

    [Fact]
    public async Task An_upload_of_no_frames_sends_nothing()
    {
        foreach (string firmware in new[] { "2.11.0", "2.4.14" }) // movie list and frame-delay firmware
        {
            var fake = new FakeTwinkly { Firmware = firmware };
            await using var device = await ConnectAsync(fake);
            int before = fake.Requests.Count;

            await Assert.ThrowsAsync<ArgumentException>(() => device.UploadMovieAsync([], 30, TestContext.Current.CancellationToken));
            Assert.Equal(before, fake.Requests.Count);
        }
    }
}

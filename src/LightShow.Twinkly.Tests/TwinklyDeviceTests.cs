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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            string? token = request.Headers.TryGetValues("X-Auth-Token", out var v) ? v.Single() : null;
            // The real device answers bodies without Content-Length (chunked) with code 1106.
            Assert.True(request.Content is null || request.Content.Headers.ContentLength is not null, $"{path} sent without Content-Length");
            Requests.Add((path, token, request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct)));

            if (path == "/xled/v1/gestalt" && GestaltUnauthorized-- > 0)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            string json = path switch
            {
                "/xled/v1/login" => $$"""{"authentication_token":"{{Convert.ToBase64String([0, 0, 0, 0, 0, 0, 0, (byte)Logins])}}","authentication_token_expires_in":14400,"challenge-response":"abc","code":1000}""",
                "/xled/v1/gestalt" => Gestalt,
                "/xled/v1/fw/version" => Version,
                "/xled/v1/movies/new" => """{"id":3,"code":1000}""",
                _ => Ok,
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static async Task<(TwinklyDevice Device, FakeTwinkly Fake)> ConnectAsync(int gestaltUnauthorized = 0)
    {
        var fake = new FakeTwinkly { GestaltUnauthorized = gestaltUnauthorized };
        var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        await device.ConnectAsync(TestContext.Current.CancellationToken);
        return (device, fake);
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

    [Fact]
    public void Discovery_ParsesReply()
    {
        byte[] reply = [63, 178, 168, 192, (byte)'O', (byte)'K', .. "Twinkly_DAEBBD"u8, 0];

        Assert.True(TwinklyDiscovery.TryParseReply(reply, out var device));
        Assert.Equal(new DiscoveredDevice("twinkly", "192.168.178.63", "Twinkly_DAEBBD"), device);
        Assert.False(TwinklyDiscovery.TryParseReply([1, 2, 3, 4, (byte)'N', (byte)'O', 0], out _));
        Assert.False(TwinklyDiscovery.TryParseReply([1, 2], out _));
    }
}

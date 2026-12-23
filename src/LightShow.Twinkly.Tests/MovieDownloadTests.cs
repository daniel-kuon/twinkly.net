using System.Net;
using System.Text;
using LightShow.Core;

namespace LightShow.Twinkly.Tests;

public class MovieDownloadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Recorded from the real device (TWS400GOP2, fw 2.11.0); a second movie added by hand.
    private const string Movies = """{"movies":[{"id":0,"name":"Moving Blend","unique_id":"AED7A5DC-7B19-4E2C-A30A-85A2A71EA4DE","descriptor_type":"aww_raw","leds_per_frame":400,"frames_number":138,"fps":15},{"id":1,"name":"LightShow","unique_id":"11111111-2222-3333-4444-555555555555","descriptor_type":"rgb_raw","leds_per_frame":400,"frames_number":2,"fps":10}],"available_frames":3239,"max_capacity":3382,"max":55,"code":1000}""";
    private const string MovieConfig = """{"frame_delay":66,"leds_number":400,"loop_type":0,"frames_number":138,"sync":{"mode":"none","compat_mode":0},"code":1000}""";
    private const string Gestalt = """{"device_name":"Buro aww","mac":"44:17:93:da:eb:bd","number_of_led":400,"led_profile":"AWW","frame_rate":14.87,"movie_capacity":3382,"code":1000}""";

    /// <summary>Serves the recorded JSON and notes every request as "METHOD path".</summary>
    private sealed class FakeTwinkly(string firmware) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string MoviesJson { get; set; } = Movies;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath["/xled/v1/".Length..];
            Requests.Add($"{request.Method} {path}");
            string json = path switch
            {
                "login" => """{"authentication_token":"AAAAAAAAAAE=","authentication_token_expires_in":14400,"challenge-response":"abc","code":1000}""",
                "gestalt" => Gestalt,
                "fw/version" => $$"""{"version":"{{firmware}}","code":1000}""",
                "movies" => MoviesJson,
                "led/movie/config" => MovieConfig,
                _ => """{"code":1000}""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<(TwinklyDevice Device, FakeTwinkly Fake)> ConnectAsync(string firmware = "2.11.0")
    {
        var fake = new FakeTwinkly(firmware);
        var device = new TwinklyDevice("192.0.2.1", new HttpClient(fake));
        await device.ConnectAsync(Ct);
        fake.Requests.Clear();
        return (device, fake);
    }

    [Fact]
    public async Task ListMovies_ParsesMovieList()
    {
        var (device, fake) = await ConnectAsync();

        var movies = await device.ListMoviesAsync(Ct);

        Assert.Equal(
        [
            new DeviceMovieInfo("AED7A5DC-7B19-4E2C-A30A-85A2A71EA4DE", "Moving Blend", 15, 400, 138, "aww_raw"),
            new DeviceMovieInfo("11111111-2222-3333-4444-555555555555", "LightShow", 10, 400, 2, "rgb_raw"),
        ], movies);
        Assert.Equal(["GET movies"], fake.Requests);
    }

    [Fact]
    public async Task ListMovies_cleans_and_caps_what_the_device_says()
    {
        var (device, fake) = await ConnectAsync();
        string longText = new string('x', 10000);
        fake.MoviesJson = $$"""{"movies":[{"id":7,"name":"a\u202Eb\n{{longText}}","unique_id":"u\n{{longText}}","descriptor_type":"d\n{{longText}}","leds_per_frame":-400,"frames_number":-3,"fps":-12},{"id":8,"name":"Fast","unique_id":"F","descriptor_type":"rgb_raw","leds_per_frame":400,"frames_number":1,"fps":2000000000}],"available_frames":-1,"max":-55,"code":1000}""";

        var movies = await device.ListMoviesAsync(Ct);

        Assert.Equal(2, movies.Count);
        Assert.Equal("a b " + new string('x', 60), movies[0].Name);
        Assert.Equal("u " + new string('x', 62), movies[0].MovieId);
        Assert.Equal("d " + new string('x', 62), movies[0].ByteFormat);
        Assert.Equal((0, 0, 0), (movies[0].Fps, movies[0].LedsPerFrame, movies[0].FrameCount));
        Assert.Equal(new DeviceMovieInfo("F", "Fast", 1000, 400, 1, "rgb_raw"), movies[1]);
        Assert.Equal(new MovieSpace(0, 2, 0), await device.GetMovieSpaceAsync(Ct));
    }

    [Fact]
    public async Task ListMovies_WithoutUniqueId_UsesTheNumericId()
    {
        var (device, fake) = await ConnectAsync();
        fake.MoviesJson = """{"movies":[{"id":7,"name":"Old","descriptor_type":"rgb_raw","leds_per_frame":400,"frames_number":3,"fps":12},{"id":8,"name":"Empty","unique_id":"","descriptor_type":"rgb_raw","leds_per_frame":400,"frames_number":1,"fps":1}],"code":1000}""";

        var movies = await device.ListMoviesAsync(Ct);

        Assert.Equal(
        [
            new DeviceMovieInfo("7", "Old", 12, 400, 3, "rgb_raw"),
            new DeviceMovieInfo("8", "Empty", 1, 400, 1, "rgb_raw"),
        ], movies);
    }

    [Fact]
    public async Task ListMovies_OldFirmware_ListsTheOneMovie()
    {
        var (device, fake) = await ConnectAsync(firmware: "2.4.16"); // before the movie list (2.5.6)

        var movies = await device.ListMoviesAsync(Ct);

        Assert.Equal([new DeviceMovieInfo("current", "current", 15, 400, 138, "aww_raw")], movies);
        Assert.Equal(["GET led/movie/config"], fake.Requests);
    }

    [Fact]
    public async Task DownloadMovie_FirmwareCannotExport_ReturnsNullWithoutAsking()
    {
        var (device, fake) = await ConnectAsync();

        Assert.Null(await device.DownloadMovieAsync("AED7A5DC-7B19-4E2C-A30A-85A2A71EA4DE", Ct));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task MovieSpace_ReadsFreeFramesAndSlots()
    {
        var (device, fake) = await ConnectAsync();

        Assert.Equal(new MovieSpace(FreeFrames: 3239, MovieCount: 2, MaxMovies: 55), await device.GetMovieSpaceAsync(Ct));
        Assert.Equal(["GET movies"], fake.Requests);
    }

    [Fact]
    public async Task DeleteAllMovies_SwitchesOffThenDeletes()
    {
        var (device, fake) = await ConnectAsync();

        await device.DeleteAllMoviesAsync(Ct);

        Assert.Equal(["POST led/mode", "DELETE movies"], fake.Requests);
    }

    [Fact]
    public async Task DeleteAllMovies_OldFirmware_IsRefusedWithoutAsking()
    {
        var (device, fake) = await ConnectAsync(firmware: "2.4.16");

        await Assert.ThrowsAsync<NotSupportedException>(() => device.DeleteAllMoviesAsync(Ct));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ListMovies_NotConnected_Throws()
    {
        await using var device = new TwinklyDevice("192.0.2.1", new HttpClient(new FakeTwinkly("2.11.0")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.ListMoviesAsync(Ct));
    }

    [Fact]
    public async Task Backup_ReportsEveryMovieAsNotDownloadable_AndOnlyReads()
    {
        var (device, fake) = await ConnectAsync();
        string root = Path.Combine(Path.GetTempPath(), $"lightshow-backup-{Guid.NewGuid():N}");
        try
        {
            var report = await new MovieBackup(root).BackupAsync(device, device, Ct);

            Assert.Equal(new BackupReport(0, 0, 2, []), report with { Errors = [] });
            Assert.Empty(report.Errors);
            Assert.All(fake.Requests, r => Assert.StartsWith("GET ", r));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Read-only: logs in and reads the movie list. Sends nothing that changes the device (no mode switch, not even "off").</summary>
    [Fact]
    public async Task Hardware_ListMovies()
    {
        string? ip = Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_IP");
        Assert.SkipWhen(string.IsNullOrEmpty(ip), "LIGHTSHOW_TWINKLY_IP is not set.");
        await using var device = new TwinklyDevice(ip!, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        await device.ConnectAsync(Ct);

        var movies = await device.ListMoviesAsync(Ct);

        foreach (var m in movies)
        {
            var downloaded = await device.DownloadMovieAsync(m.MovieId, Ct);
            TestContext.Current.TestOutputHelper?.WriteLine($"{m} downloadable={downloaded is not null}");
            Assert.NotEmpty(m.MovieId);
            Assert.Equal(device.PixelCount, m.LedsPerFrame);
            Assert.True(m.Fps > 0 && m.FrameCount > 0);
            Assert.EndsWith("_raw", m.ByteFormat);
        }
    }
}

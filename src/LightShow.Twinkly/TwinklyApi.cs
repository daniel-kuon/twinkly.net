using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightShow.Twinkly;

internal class Reply
{
    public int Code { get; init; }
}

internal sealed class LoginReply : Reply
{
    public string AuthenticationToken { get; init; } = "";
    public int AuthenticationTokenExpiresIn { get; init; }
    [JsonPropertyName("challenge-response")] public string ChallengeResponse { get; init; } = "";
}

internal sealed class GestaltReply : Reply
{
    public string Mac { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public int NumberOfLed { get; init; }
    public string LedProfile { get; init; } = "";
    public double FrameRate { get; init; }
    public int MovieCapacity { get; init; }
}

internal sealed class VersionReply : Reply
{
    public string Version { get; init; } = "";
}

internal sealed class MovieReply : Reply
{
    public int Id { get; init; }
}

internal sealed class MoviesReply : Reply
{
    public List<MovieEntry> Movies { get; init; } = [];
    public int AvailableFrames { get; init; }
    public int Max { get; init; }
}

internal sealed class MovieEntry
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public string? UniqueId { get; init; }
    public string DescriptorType { get; init; } = "";
    public int LedsPerFrame { get; init; }
    public int FramesNumber { get; init; }
    public int Fps { get; init; }
}

internal sealed class MovieConfigReply : Reply
{
    public int FrameDelay { get; init; }
    public int LedsNumber { get; init; }
    public int FramesNumber { get; init; }
}

/// <summary>The xled REST calls the driver needs, with token handling. Not thread-safe.</summary>
internal sealed class TwinklyApi(string address, HttpClient http)
{
    private const int OkCode = 1000;
    private const int MaxReplyBytes = 1 << 20; // the largest real reply (the movie list) is a few kilobytes
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private string? _token;

    /// <summary>Current token as the 8 raw bytes real-time UDP packets carry.</summary>
    public byte[] TokenBytes => Convert.FromBase64String(_token ?? throw new InvalidOperationException("Not logged in."));

    /// <summary>When the current token stops being accepted, per the device.</summary>
    public DateTime TokenExpiresUtc { get; private set; }

    /// <summary>Challenge login as in the old client. A successful verify invalidates any earlier token.</summary>
    public async Task LoginAsync(CancellationToken ct)
    {
        string challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var login = await SendOnceAsync<LoginReply>(HttpMethod.Post, "login", JsonBody(new { challenge }), null, ct);
        await SendOnceAsync<Reply>(HttpMethod.Post, "verify",
            JsonBody(new Dictionary<string, string> { ["challenge-response"] = login.ChallengeResponse }), login.AuthenticationToken, ct);
        _token = login.AuthenticationToken;
        TokenExpiresUtc = DateTime.UtcNow.AddSeconds(login.AuthenticationTokenExpiresIn);
    }

    public Task<GestaltReply> GetGestaltAsync(CancellationToken ct) => SendAsync<GestaltReply>(HttpMethod.Get, "gestalt", null, ct);

    public Task<VersionReply> GetFirmwareVersionAsync(CancellationToken ct) => SendAsync<VersionReply>(HttpMethod.Get, "fw/version", null, ct);

    public Task<T> GetAsync<T>(string path, CancellationToken ct) where T : Reply => SendAsync<T>(HttpMethod.Get, path, null, ct);

    public Task<T> DeleteAsync<T>(string path, CancellationToken ct) where T : Reply => SendAsync<T>(HttpMethod.Delete, path, null, ct);

    /// <param name="mode">"off", "rt", "movie" or "color".</param>
    public Task SetModeAsync(string mode, CancellationToken ct) => PostAsync<Reply>("led/mode", new { mode }, ct);

    public Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : Reply =>
        SendAsync<T>(HttpMethod.Post, path, () => JsonBody(body), ct);

    public Task<T> PostBytesAsync<T>(string path, byte[] body, CancellationToken ct) where T : Reply =>
        SendAsync<T>(HttpMethod.Post, path,
            () => new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } }, ct);

    // Serialized up front so the request carries Content-Length: the device answers chunked bodies (what JsonContent
    // sends) with code 1106.
    private static ByteArrayContent JsonBody(object body) =>
        new(JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), Json)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

    /// <summary>Raised after a call was refused (401: another client logged in and took the token) and a new login
    /// succeeded.</summary>
    public event Action? LoginRenewed;

    /// <summary>Authenticated call. On 401 logs in again and retries once.</summary>
    private async Task<T> SendAsync<T>(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken ct) where T : Reply
    {
        if (_token is null)
            await LoginAsync(ct);
        try
        {
            return await SendOnceAsync<T>(method, path, content?.Invoke(), _token, ct);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            await LoginAsync(ct);
            LoginRenewed?.Invoke();
            return await SendOnceAsync<T>(method, path, content?.Invoke(), _token, ct);
        }
    }

    private async Task<T> SendOnceAsync<T>(HttpMethod method, string path, HttpContent? content, string? token, CancellationToken ct) where T : Reply
    {
        using var request = new HttpRequestMessage(method, $"http://{address}/xled/v1/{path}") { Content = content };
        if (token is not null)
            request.Headers.Add("X-Auth-Token", token);

        // One deadline for the whole call. HttpClient's own timeout ends with the headers here (ResponseHeadersRead),
        // so a body that trickles in or stops would otherwise never end.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (http.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(http.Timeout);
        T? reply;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaxReplyBytes, deadline.Token); // HttpRequestException for a longer reply
            reply = await response.Content.ReadFromJsonAsync<T>(Json, deadline.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Twinkly {path}: no complete reply within {http.Timeout.TotalSeconds:0.#} s.", e);
        }
        if (reply is null)
            throw new HttpRequestException($"Twinkly {path}: empty reply.");
        if (reply.Code != OkCode)
            throw new HttpRequestException($"Twinkly {path}: device returned code {reply.Code}.");
        return reply;
    }
}

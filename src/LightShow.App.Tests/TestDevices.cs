using System.Runtime.CompilerServices;
using LightShow.App.ViewModels;
using LightShow.Core;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App.Tests;

/// <summary>The app's shell as <see cref="App.ConfigureServices"/> builds it, without a network: the search finds
/// nothing and no address answers. (A first start opens the wizard, which searches.)</summary>
internal static class TestShell
{
    public static ShellViewModel Create(Workspace workspace, AppSettings settings) =>
        App.ConfigureServices(workspace, settings)
            .AddSingleton<IDeviceDiscovery>(new ListDiscovery([]))
            .AddSingleton<DeviceFactory>((_, _) => new FlakyDevice(new VirtualDevice("nobody", 1)) { FailConnects = int.MaxValue })
            .BuildServiceProvider().GetRequiredService<ShellViewModel>();
}

/// <summary>A network search that finds exactly the given devices.</summary>
internal sealed class ListDiscovery(List<DiscoveredDevice> found) : IDeviceDiscovery
{
    public async IAsyncEnumerable<DiscoveredDevice> DiscoverAsync(TimeSpan timeout, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var d in found)
        {
            await Task.Yield();
            yield return d;
        }
    }
}

/// <summary>A device whose next <see cref="FailConnects"/> connects fail.</summary>
internal sealed class FlakyDevice(VirtualDevice inner) : ILightDevice
{
    public int FailConnects, Connects, OffCalls;
    public bool FailSends;
    /// <summary>Switching off does not return before this completes.</summary>
    public Task OffGate = Task.CompletedTask;
    public VirtualDevice Inner => inner;
    public string Id => inner.Id;
    public string Name => inner.Name;
    public int PixelCount => inner.PixelCount;
    public ColorFormat ColorFormat => inner.ColorFormat;
    public DeviceCapabilities Capabilities => inner.Capabilities;

    public Task ConnectAsync(CancellationToken ct = default)
    {
        Connects++;
        return FailConnects-- > 0 ? Task.FromException(new IOException("no answer")) : Task.CompletedTask;
    }

    public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) =>
        FailSends ? Task.FromException(new IOException("login ran out")) : inner.SendFrameAsync(frame, ct);
    public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
    public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
    public async Task SetOffAsync(CancellationToken ct = default)
    {
        OffCalls++;
        await OffGate;
        await inner.SetOffAsync(ct);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>A device that reports a firmware version and, for an unknown one, a note.</summary>
internal sealed class NotedDevice(VirtualDevice inner, string? firmware, string? note) : ILightDevice
{
    public string? Firmware => firmware;
    public string? FirmwareNote => note;
    public string Id => inner.Id;
    public string Name => inner.Name;
    public int PixelCount => inner.PixelCount;
    public ColorFormat ColorFormat => inner.ColorFormat;
    public DeviceCapabilities Capabilities => inner.Capabilities;
    public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
    public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => inner.SendFrameAsync(frame, ct);
    public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
    public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
    public Task SetOffAsync(CancellationToken ct = default) => inner.SetOffAsync(ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

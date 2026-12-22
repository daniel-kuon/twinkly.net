using System.Numerics;
using System.Runtime.CompilerServices;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Reconstruction;
using LightShow.Scanning.Simulation;
using Microsoft.Extensions.DependencyInjection;

namespace LightShow.App.Tests;

// RULE for the App tests: a plain [Fact] never builds an OutputEngine, ShowDocument, calibration, music, scan, bake
// or correction object without `post: a => a()` (and a FakeTimeProvider wherever it takes a clock). The defaults post
// to Dispatcher.UIThread and use the system clock: a timer left running fires on a pool thread during whatever test
// runs next, and a thread that touches the dispatcher inside an [AvaloniaFact]'s reset becomes its owner ("a different
// thread owns it", a Test Case Cleanup Failure).

/// <summary>The app's shell as <see cref="App.ConfigureServices"/> builds it, without a network: the search finds
/// nothing and no address answers. (A first start opens the wizard, which searches.)</summary>
internal static class TestShell
{
    public static ShellViewModel Create(Workspace workspace, AppSettings settings) =>
        App.ConfigureServices(workspace, settings).WithOwnClock(workspace)
            .AddSingleton<IDeviceDiscovery>(new ListDiscovery([]))
            .AddSingleton<DeviceFactory>((_, _) => new FlakyDevice(new VirtualDevice("nobody", 1)) { FailConnects = int.MaxValue })
            .BuildServiceProvider().GetRequiredService<ShellViewModel>();
}

internal static class TestServices
{
    /// <summary>The show gets a clock no test advances and posts inline: its autosave timer never fires on a pool thread
    /// after the test, where it would touch the UI dispatcher in the middle of the next test's reset.</summary>
    public static IServiceCollection WithOwnClock(this IServiceCollection services, Workspace workspace) =>
        services.AddSingleton(_ => new ShowDocument(workspace, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a()));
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
    /// <summary>Connecting does not return before this completes, unless its token is cancelled.</summary>
    public Task ConnectGate = Task.CompletedTask;
    public VirtualDevice Inner => inner;
    public string Id => inner.Id;
    public string Name => inner.Name;
    public int PixelCount => inner.PixelCount;
    public ColorFormat ColorFormat => inner.ColorFormat;
    public DeviceCapabilities Capabilities => inner.Capabilities;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        Connects++;
        await ConnectGate.WaitAsync(ct);
        if (FailConnects-- > 0) throw new IOException("no answer");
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

/// <summary>Scans to correct.</summary>
internal static class TestScans
{
    /// <summary>20 LEDs of one string in a line along X, 10 cm apart, all measured, but: LED 10 is uncertain and 3 m
    /// off the line (a stray), LED 5 is uncertain and 1 cm off it (near its neighbours).</summary>
    public static Installation Line(string device = "dev")
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo(device, "virtual", device, "Line", 20, ColorFormat.Rgb)]);
        inst.Name = "Line";
        for (int i = 0; i < 20; i++)
            (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (new Vector3(i * 0.1f, 0, 0), LedStatus.Measured, 0.9f);
        (inst.Leds[10].Position, inst.Leds[10].Status, inst.Leds[10].Confidence) = (new Vector3(1, 3, 0), LedStatus.Uncertain, 0.4f);
        (inst.Leds[5].Position, inst.Leds[5].Status, inst.Leds[5].Confidence) = (new Vector3(0.5f, 0.01f, 0), LedStatus.Uncertain, 0.4f);
        return inst;
    }
}

/// <summary>Simulated lights, the installation a scan of them gave (with gaps), and a camera that sees what is lit.</summary>
internal sealed class GapRig
{
    public required VirtualDevice Device;
    public required Installation Inst;
    public required Vector3[] Truth;
    public required int[] Gaps;
    /// <summary>Per camera position: where each LED shows (null: hidden).</summary>
    public required Vector2?[][] Pixels;
    public (int Width, int Height) Size;
    public int Position;
    public Vector2 Shift;
    /// <summary>Lights that show elsewhere than they are, or twice: LED → pixels instead of its own.</summary>
    public Dictionary<int, Vector2[]> Odd = [];

    /// <summary>A pass without waits.</summary>
    public static GapFillService Fast => new() { Hold = TimeSpan.Zero, Warmup = TimeSpan.Zero };

    /// <summary>The lights as the pass reaches them: <see cref="Device"/>, with what is made to go wrong on the way.</summary>
    public Troubled Lights => field ??= new Troubled(Device);
    public IReadOnlyDictionary<string, ILightDevice> Devices => new Dictionary<string, ILightDevice> { [Device.Id] = Lights };

    public FakeCameraSource Camera() => new([Device], lit => SyntheticFrames.Lit(Size.Width, Size.Height,
        Enumerable.Range(0, lit.Count).Where(i => lit[i])
            .SelectMany(i => Odd.TryGetValue(i, out var odd) ? odd : Pixels[Position][i] is { } p ? [p] : Array.Empty<Vector2>())
            .Select(p => p + Shift)));

    private static Installation Scanned(int leds, ScanMode mode) =>
        new() { Devices = [new DeviceInfo("dev", "virtual", "x", "Lights", leds, ColorFormat.Rgb)], Mode = mode };

    private GapRig Open(params int[] gaps)
    {
        foreach (int g in gaps) Inst.Leds[g] = new Led { Ref = Inst.Leds[g].Ref, Status = LedStatus.Interpolated, Confidence = 0.3f };
        return this;
    }

    /// <summary>A grid of 120 LEDs 1.6 m wide, the string running back and forth, scanned from 2 m; every 6th LED was not seen.</summary>
    public static GapRig Wall()
    {
        const int leds = 120, perRow = 13;
        var tree = new SyntheticTree(
            [.. Enumerable.Range(0, leds).Select(i => new Vector3(((i / perRow % 2 == 0 ? i % perRow : perRow - 1 - i % perRow) - 6) * 0.12f, 0.6f + i / perRow * 0.12f, 0))],
            [.. Enumerable.Repeat(Vector3.UnitZ, leds)]);
        var cam = SimCamera.LookAt(new Vector3(0, 1.1f, 2), new Vector3(0, 1.1f, 0), 600, 640, 480);
        var inst = Scanned(leds, ScanMode.Wall2D);
        inst.Leds = LedAssessor.Assess([.. Enumerable.Range(0, leds).Select(i => new LedRef("dev", i))],
            Reconstructor.Solve2D(SyntheticObservations.Observe(tree, cam, 0, 1), 1.44f), ScanMode.Wall2D);
        Assert.All(inst.Leds, l => Assert.Equal(LedStatus.Measured, l.Status));
        return new GapRig
        {
            Device = new VirtualDevice("dev", leds), Inst = inst, Truth = [.. inst.Leds.Select(l => l.Position)], Size = (640, 480),
            Pixels = [[.. tree.Positions.Select(p => cam.Project(p))]], Gaps = [.. Enumerable.Range(0, leds).Where(i => i % 6 == 3)],
        }.Open([.. Enumerable.Range(0, leds).Where(i => i % 6 == 3)]);
    }

    /// <summary>A 2 m tree of 300 LEDs with known positions and camera facts, seen from two of eight stops around it;
    /// 12 LEDs both stops see were not measured.</summary>
    public static GapRig Tree()
    {
        var tree = SyntheticTree.Cone(300);
        var cams = SimCamera.Ring(8).Take(2).ToArray();
        var views = cams.Select((cam, c) => SyntheticObservations.Observe(tree, cam, 0, c + 1).ById).ToArray();
        var inst = Scanned(300, ScanMode.Tree3D);
        inst.Leds = [.. tree.Positions.Select((p, i) => new Led { Ref = new LedRef("dev", i), Position = p, Status = LedStatus.Measured, Confidence = 0.9f, Observations = 3 })];
        inst.Calibration = new ScanCalibration(1000, 0, 1280, 720, 8);
        int[] both = [.. Enumerable.Range(0, 300).Where(i => views.All(v => v.ContainsKey(i)))];
        int[] gaps = [.. both.Where((_, n) => n % (both.Length / 12) == 1).Take(12)];
        return new GapRig
        {
            Device = new VirtualDevice("dev", 300), Inst = inst, Truth = tree.Positions, Size = (1280, 720), Gaps = gaps,
            Pixels = [.. views.Select(v => Enumerable.Range(0, 300).Select(i => v.TryGetValue(i, out var o) ? o.Pixel : (Vector2?)null).ToArray())],
        }.Open(gaps);
    }

    /// <summary>One camera pixel in meters on the wall.</summary>
    public float PixelSize => 1.44f / (Pixels[0].Max(p => p!.Value.X) - Pixels[0].Min(p => p!.Value.X));
}

/// <summary>A device whose sends or switch-offs can be made to fail.</summary>
internal sealed class Troubled(VirtualDevice inner) : ILightDevice
{
    public volatile bool SendFails;
    /// <summary>This many switch-offs fail before one works.</summary>
    public int OffFailures;
    /// <summary>While set, a send does not return before it completes, whatever its token says.</summary>
    public volatile Task? SendGate;
    public SemaphoreSlim Hung { get; } = new(0);
    public int OffCalls;
    public string Id => inner.Id;
    public string Name => inner.Name;
    public int PixelCount => inner.PixelCount;
    public ColorFormat ColorFormat => inner.ColorFormat;
    public DeviceCapabilities Capabilities => inner.Capabilities;
    public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
    public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) =>
        SendFails ? Task.FromException(new IOException("no answer")) : SendGate is { } gate ? HangAsync(gate) : inner.SendFrameAsync(frame, ct);
    private async Task HangAsync(Task gate)
    {
        Hung.Release();
        await gate.ConfigureAwait(false);
    }
    public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
    public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
    public Task SetOffAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref OffCalls);
        return Interlocked.Decrement(ref OffFailures) >= 0 ? Task.FromException(new IOException("no answer")) : inner.SetOffAsync(ct);
    }
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

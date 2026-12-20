using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>One numeric effect parameter with a slider range guessed from its default.</summary>
public sealed partial class ParamViewModel(string name, float value, Action<string, float> changed) : ObservableObject
{
    public string Name => name;
    // ponytail: effects do not declare parameter ranges; twice the default is a guess. The number box takes any value.
    public double Min { get; } = Math.Min(0, 2 * value);
    public double Max { get; } = Math.Max(1, 2 * value);
    [ObservableProperty] public partial double Value { get; set; } = value;
    partial void OnValueChanged(double value) => changed(name, (float)value);
}

/// <summary>Plays one effect on an installation's real lights, with a preview. Nothing lights up before Play is pressed and
/// Stop switches the lights off; no error leaves this class, they end up in <see cref="Status"/>.</summary>
public sealed partial class EffectTestViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly DeviceAccess _access;
    private readonly Action<Action> _post;
    private readonly Lock _gate = new(); // the render loop and the parameter editors share the effect
    private Effect _effect = null!;
    private Scene _scene = null!;
    private ShowRenderer? _renderer;
    private LedGeometry? _geometry;
    private double _effectStart;
    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask;

    /// <param name="post">Runs an action on the UI thread; tests pass a direct call.</param>
    public EffectTestViewModel(Workspace workspace, AppSettings settings, DeviceAccess? access = null, Action<Action>? post = null) : base("Effects")
    {
        _workspace = workspace;
        _settings = settings;
        _access = access ?? new DeviceAccess();
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        SelectedEffect = Effects.FirstOrDefault(e => e.TypeName == "chase") ?? Effects[0];
        Refresh();
    }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }

    public IReadOnlyList<EffectInfo> Effects => EffectRegistry.All;
    [ObservableProperty] public partial EffectInfo SelectedEffect { get; set; }
    public ObservableCollection<ParamViewModel> Params { get; } = [];

    /// <summary>Frames per second rendered; applies from the next Play.</summary>
    [ObservableProperty] public partial double Fps { get; set; } = 15;
    [ObservableProperty] public partial bool IsPlaying { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Pick an installation and an effect, then press Play.";
    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<Rgb>? Colors { get; private set; }

    [RelayCommand]
    public void Refresh()
    {
        string? keep = Selected?.Id ?? _settings.LastInstallationId;
        Installations.Clear();
        try
        {
            foreach (var c in InstallationChoice.Load(_workspace)) Installations.Add(c);
        }
        catch (Exception e) { Status = e.Message; }
        Selected = Installations.FirstOrDefault(i => i.Id == keep) ?? Installations.FirstOrDefault();
    }

    public override void Entered() => Refresh();

    /// <summary>Leaving the screen stops the output and switches the lights off.</summary>
    public override Task LeaveAsync() => Stop();

    partial void OnSelectedChanged(InstallationChoice? value)
    {
        if (value == null || IsPlaying) return;
        try { Positions = [.. _workspace.LoadInstallation(value.Id).Leds.Select(l => l.Position)]; }
        catch (Exception e) { Status = e.Message; }
    }

    partial void OnSelectedEffectChanged(EffectInfo value)
    {
        if (value == null) return; // the combo box clears its selection while its list changes
        lock (_gate)
        {
            _effect = value.Create();
            _scene = new Scene { Name = "Test", Layers = [new Layer { Content = _effect }] };
            _renderer = _geometry == null ? null : NewRenderer(_geometry);
            _effectStart = -1; // the loop restarts the effect's clock
        }
        Params.Clear();
        foreach (var (name, p) in _effect.Params.OrderBy(p => p.Key))
            if (p is ConstantParam c)
                Params.Add(new ParamViewModel(name, c.Value, (n, v) => { lock (_gate) _effect.Params[n] = new ConstantParam(v); }));
    }

    private ShowRenderer NewRenderer(LedGeometry geometry) => new(new Show { Scenes = [_scene] }, geometry) { LiveMode = true };

    [RelayCommand]
    private async Task Play()
    {
        if (IsPlaying) return;
        try
        {
            if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (create one on the Scan screen).");
            var inst = _workspace.LoadInstallation(choice.Id);
            if (inst.Leds.Count == 0) throw new InvalidOperationException("The installation has no LEDs.");
            var geometry = LedGeometry.From(inst);
            Positions = geometry.Position;
            Status = "Connecting…";
            var devices = await _access.ConnectAllAsync(inst);
            var router = new FrameRouter(inst, devices);
            router.Error += (id, e) => _post(() => Status = $"Sending to '{id}' failed (retrying): {e.Message}");
            lock (_gate)
            {
                _geometry = geometry;
                _renderer = NewRenderer(geometry);
                _effectStart = -1;
            }
            _settings.LastInstallationId = choice.Id;
            _cts = new CancellationTokenSource();
            IsPlaying = true;
            Status = $"Playing on {inst.Leds.Count} LEDs.";
            _run = RunAsync(router, devices.Values, inst.Leds.Count, Math.Clamp(Fps, 1, 60), _cts.Token);
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>Stops the loop and switches the lights off.</summary>
    [RelayCommand]
    private async Task Stop()
    {
        _cts?.Cancel();
        await _run;
    }

    private async Task RunAsync(FrameRouter router, IEnumerable<ILightDevice> devices, int ledCount, double fps, CancellationToken ct)
    {
        string? end = "Stopped. The lights are off.";
        try
        {
            await Task.Run(async () =>
            {
                var clock = Stopwatch.StartNew();
                var frame = new Rgb[ledCount];
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1 / fps));
                do
                {
                    lock (_gate)
                    {
                        double now = clock.Elapsed.TotalSeconds;
                        if (_effectStart < 0) _effectStart = now;
                        _renderer!.RenderScene(_scene, now - _effectStart, MusicFrame.Silent, frame);
                    }
                    await router.SendAsync(frame, ct);
                    var shown = frame.ToArray();
                    _post(() => Colors = shown);
                } while (await timer.WaitForNextTickAsync(ct));
            }, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { end = $"Stopped: {e.Message}"; }

        try { await router.StopAsync(turnOff: true); }
        catch (Exception e) { end = $"The lights could not be switched off: {e.Message}"; }
        foreach (var d in devices)
            try { await d.DisposeAsync(); } catch (Exception) { /* closing a dead connection */ }
        _post(() =>
        {
            IsPlaying = false;
            Status = end;
        });
    }
}

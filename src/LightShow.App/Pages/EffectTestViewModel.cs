using System.Collections.ObjectModel;
using System.Numerics;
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

/// <summary>Plays one effect on an installation's real lights (through <see cref="OutputEngine"/>), with a preview.
/// Nothing lights up before Play is pressed and Stop switches the lights off; no error leaves this class, they end up
/// in <see cref="Status"/>.</summary>
public sealed partial class EffectTestViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly OutputEngine _output;
    private Scene _scene = null!;
    private bool _connecting;

    public EffectTestViewModel(Workspace workspace, AppSettings settings, OutputEngine output) : base("Effects")
    {
        _workspace = workspace;
        _settings = settings;
        _output = output;
        output.StatusChanged += () =>
        {
            if (!IsPlaying || _connecting) return; // another screen's output, or the engine stopping what played before
            Status = output.StatusText;
            if (output.Status == OutputStatus.Stopped) IsPlaying = false; // it stopped by itself
        };
        output.FrameRendered += frame =>
        {
            if (IsPlaying) Colors = frame;
        };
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
        var effect = value.Create();
        _scene = new Scene { Name = "Test", Layers = [new Layer { Content = effect }] };
        if (IsPlaying && !_connecting) _output.Play(_scene);
        Params.Clear();
        foreach (var (name, p) in effect.Params.OrderBy(p => p.Key))
            if (p is ConstantParam c)
                Params.Add(new ParamViewModel(name, c.Value, (n, v) => { lock (_output.Sync) effect.Params[n] = new ConstantParam(v); }));
    }

    [RelayCommand]
    private async Task Play()
    {
        if (IsPlaying) return;
        IsPlaying = _connecting = true;
        try
        {
            if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (create one on the Scan screen).");
            var inst = _workspace.LoadInstallation(choice.Id);
            Positions = [.. inst.Leds.Select(l => l.Position)];
            Status = "Connecting…";
            await _output.StartAsync(inst, new Show(), Math.Clamp(Fps, 1, 60));
            if (!IsPlaying) // stopped or left while connecting
            {
                await _output.StopAsync();
                return;
            }
            _output.Play(_scene);
            _settings.LastInstallationId = choice.Id;
            Status = _output.StatusText;
        }
        catch (Exception e)
        {
            IsPlaying = false;
            Status = e.Message;
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>Stops the output and switches the lights off. Does nothing while this screen is not playing, so
    /// leaving it never stops what another screen plays.</summary>
    [RelayCommand]
    private async Task Stop()
    {
        if (!IsPlaying) return;
        IsPlaying = false;
        await _output.StopAsync();
        Status = _output.StatusText is { Length: > 0 } text ? text : "Stopped.";
    }
}

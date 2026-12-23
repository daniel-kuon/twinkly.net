using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

// What the guided scan (GuidedScanViewModel) does with the installation: the same corrections, undo and lights as the
// buttons of the advanced steps, one call each. The camera is the caller's: it runs already and stays on.
public sealed partial class CorrectionViewModel
{
    /// <summary>With <see cref="OnLights"/>: every LED is lit, to aim the camera and to compare with the picture.</summary>
    [ObservableProperty] public partial bool AllOn { get; private set; }

    internal Installation? Current => _inst;

    /// <summary>Lights every LED, or ends whatever this screen lights.</summary>
    /// <returns>Whether the lights show it; <see cref="Status"/> says why not.</returns>
    internal async Task<bool> ShowAllAsync(bool on)
    {
        EndPlacing();
        SelectedIndex = -1;
        AllOn = on;
        OnLights = on;
        await SyncOutputAsync();
        return OnLights == on;
    }

    /// <summary>Works out where the camera stands by flashing known LEDs. The lights are off afterwards.</summary>
    /// <exception cref="InvalidOperationException">It cannot be worked out; the message says what to do.</exception>
    internal async Task<CameraFix> FindCameraAsync(CancellationToken ct)
    {
        var inst = _inst ?? throw new InvalidOperationException("Pick an installation first.");
        var (lease, devices) = await TakeLightsAsync(inst, "finding the camera's place", ct);
        using (lease) return await GapFill.LocateAsync(inst, devices, _camera!, s => _post(() => Status = s), ct);
    }

    /// <summary>Looks for every LED without a measured position, one at a time. What is found is one step for
    /// <see cref="UndoCommand"/>, also when it is cancelled half way. The lights are off afterwards.</summary>
    /// <param name="known">Where the camera stands, if that is known.</param>
    internal async Task<GapFillResult> FindMissingAsync(CameraFix? known, CancellationToken ct)
    {
        var inst = _inst ?? throw new InvalidOperationException("Pick an installation first.");
        var (lease, devices) = await TakeLightsAsync(inst, "finding the missing LEDs", ct);
        using var _ = lease;
        var result = await GapFill.FillAsync(inst, devices, _camera!, _rays, s => _post(() => Status = s), ct, known, keepOnCancel: true);
        if (_inst != inst) return result; // another installation was opened meanwhile
        var found = result.Placed.ToDictionary(p => inst.Leds[p.Key], p => p.Value);
        Apply([.. result.Placed.Keys], led => GapFillService.Apply(led, found[led]));
        return result;
    }

    /// <summary>What to add if a pass could not switch the lights off, else "".</summary>
    internal string LightsWarning() => GapFill.TakeOffWarning();

    /// <summary>One LED blinks and <see cref="PlaceHere"/> places it.</summary>
    /// <returns>False if the lights could not be reached; <see cref="Status"/> says why.</returns>
    internal async Task<bool> BlinkForPlacingAsync(int index, CameraFix fix)
    {
        if (_fix != fix) _clickedHere.Clear(); // the camera stands elsewhere: another line of sight, not a better one
        (_fix, IsPlacing, AllOn, _oneByOne) = (fix, true, false, true);
        SelectedIndex = index;
        OnLights = true;
        await SyncOutputAsync();
        return OnLights;
    }

    private bool _oneByOne; // the guided scan says which LED is next

    /// <summary>The user clicked the blinking LED. A tree LED seen from one side only is put as far out as its
    /// neighbours (uncertain) until it is clicked or found from another side.</summary>
    /// <returns>False if it could not be placed; <see cref="Status"/> says why.</returns>
    internal bool PlaceHere(Vector2 pixel)
    {
        if (!CanPlace) return false;
        int before = _undo.Count;
        PlaceClick(pixel);
        if (_undo.Count == before) PlaceByDepth();
        return _undo.Count > before;
    }

    /// <summary>Another scan of a wall from any place: the LEDs it saw that had no measured position get one, the
    /// others stay where they are.</summary>
    /// <returns>How many were placed.</returns>
    internal int PlaceSeen(CameraFix fix, IReadOnlyDictionary<int, Observation> seen)
    {
        if (_inst is not { } inst) return 0;
        var at = GapFillService.Gaps(inst.Leds).Where(seen.ContainsKey).ToDictionary(i => i, i => fix.Ray(seen[i].Pixel).Origin);
        foreach (int off in GapFillService.AwayFromNeighbours(inst.Leds, [.. at.Keys], GapFill.NeighbourFitFactor, i => at.TryGetValue(i, out var p) ? p : null))
            at.Remove(off); // a reflection
        var to = at.ToDictionary(a => inst.Leds[a.Key], a => a.Value);
        Apply([.. at.Keys], led => GapFillService.Apply(led, new GapPlacement(to[led], true, 1)));
        return at.Count;
    }
}

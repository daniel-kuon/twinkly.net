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

    /// <summary>Another scan of a wall from any place: every LED it saw is put where it was seen. The others go along
    /// with their neighbours; where the neighbours moved visibly they are not measured any more, so that
    /// <see cref="FindMissingAsync"/> looks for them. An LED placed by hand stays by hand unless it was seen close by.</summary>
    /// <returns>How many it measured, how many of those had no measured position before, and how many are in doubt now.</returns>
    internal (int Seen, int New, int InDoubt) MeasureAgain(CameraFix fix, IReadOnlyDictionary<int, Observation> seen)
    {
        if (_inst is not { } inst) return default;
        var leds = inst.Leds;
        var gaps = GapFillService.Gaps(leds).ToHashSet();
        var at = seen.Where(s => s.Key >= 0 && s.Key < leds.Count).ToDictionary(s => s.Key, s => fix.Ray(s.Value.Pixel).Origin);
        foreach (int off in GapFillService.AwayFromNeighbours(leds, at.Keys.Where(gaps.Contains).ToArray(), GapFill.NeighbourFitFactor, i => at.TryGetValue(i, out var p) ? p : null))
            at.Remove(off); // a reflection

        var moved = at.Where(a => leds[a.Key].Status == LedStatus.Measured).Select(a => (From: leds[a.Key].Position, By: a.Value - leds[a.Key].Position)).ToArray();
        Vector3 Along(Vector3 from) // the median of the nearest five: one that was wrong before does not pull
        {
            var near = moved.OrderBy(m => Vector3.DistanceSquared(m.From, from)).Take(5).ToArray();
            return near.Length == 0 ? from : from + new Vector3(near.Select(m => m.By.X).Order().ElementAt(near.Length / 2), near.Select(m => m.By.Y).Order().ElementAt(near.Length / 2), 0);
        }
        float Pixels(Vector3 a, Vector3 b) => fix.PixelOf(a) is { } p && fix.PixelOf(b) is { } q ? Vector2.Distance(p, q) : 0;

        var to = new Dictionary<Led, (Vector3 Position, bool Seen, bool InDoubt)>();
        for (int i = 0; i < leds.Count; i++)
        {
            var along = Along(leds[i].Position);
            bool byHand = leds[i].Status == LedStatus.Manual;
            bool take = at.TryGetValue(i, out var place) && (!byHand || Pixels(place, along) <= AgainPixels);
            to[leds[i]] = (take ? place : along, take, !take && leds[i].Status == LedStatus.Measured && Pixels(along, leds[i].Position) > CameraFix.AgreePixels);
        }
        var counts = (to.Values.Count(t => t.Seen), Enumerable.Range(0, leds.Count).Count(i => gaps.Contains(i) && to[leds[i]].Seen), to.Values.Count(t => t.InDoubt));
        if (counts.Item1 > 0)
            Apply([.. Enumerable.Range(0, leds.Count)], led =>
            {
                var (position, taken, inDoubt) = to[led];
                if (taken || inDoubt) GapFillService.Apply(led, new GapPlacement(position, taken, 1));
                else led.Position = position;
            });
        return counts;
    }

    /// <summary>Another scan of a wall fits the one before when its LEDs are seen within this many pixels of there: the
    /// lights may hang differently by now, or the camera may look from another angle.</summary>
    // ponytail: enough for a net that was moved by hand (24 pixels in the test); one that was hung up anew needs Start over.
    internal const float AgainPixels = 30;
}

using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Reconstruction;

namespace LightShow.App.Pages;

/// <summary>The camera stops an installation's positions were computed from (<c>installations/&lt;id&gt;.stops.json</c>),
/// kept so a stop added later can be solved together with them.</summary>
/// <param name="Chain">The LEDs the ids in <paramref name="Stops"/> count through (<see cref="ScanSolver.Chain"/>);
/// stops of another chain are useless.</param>
/// <param name="Angles">Per stop, where the camera stood around the tree in degrees (null: the solve could not place it).</param>
public sealed record SavedStops(string[] Chain, List<StopObservations> Stops, List<double?> Angles)
{
    /// <summary>The newest file format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;
    public int Version { get; init; } = CurrentVersion;
    public ScanMode Mode { get; init; }
    /// <summary>Tree height or wall width in meters the stops were last solved with.</summary>
    public float Size { get; init; }
    /// <summary>Captured in demo mode: simulated, not to be mixed with stops of the real lights.</summary>
    public bool Demo { get; init; }
}

/// <summary>What solving the stops gave: the raw result, the LEDs as they would be saved, the camera facts (3D only),
/// and the mode and size (tree height or wall width, meters) it was solved for.</summary>
public sealed record ScanSolution(ReconstructionResult Result, List<Led> Leds, ScanCalibration? Calibration, ScanMode Mode, float Size);

/// <summary>From camera stops to an installation's LED positions. LED ids are indexes into
/// <see cref="Installation.Leds"/>: all devices of the installation in chain order, scanned together.</summary>
public static class ScanSolver
{
    /// <summary>Degrees of the circle around the tree one coverage sector stands for.</summary>
    public const int SectorDegrees = 30;
    /// <summary>A stop counts for the sectors whose middle is within this many degrees of it.</summary>
    // ponytail: a guess at how far around the tree one photo is good for; tune on a real tree.
    public const double StopReachDegrees = 45;

    /// <summary>"deviceId:ledCount" per device, in chain order.</summary>
    public static string[] Chain(Installation inst) => [.. inst.Devices.Select(d => $"{d.Id}:{d.PixelCount}")];

    /// <summary>Tree: all stops together (needs two). Wall: the last stop alone.</summary>
    /// <param name="size">Tree height or wall width in meters.</param>
    /// <returns><see cref="ScanSolution.Result"/> says whether it worked; the LEDs are only meaningful if it did.</returns>
    // ponytail: wall mode does not average several stops from the same spot; the newest one wins.
    public static ScanSolution Solve(Installation inst, ScanMode mode, IReadOnlyList<StopObservations> stops, float size)
    {
        var result = mode == ScanMode.Wall2D
            ? Reconstructor.Solve2D(stops[^1], size)
            : Reconstructor.Solve(stops, new ReconstructionOptions(TreeHeight: size));
        var leds = LedAssessor.Assess([.. inst.Leds.Select(l => l.Ref)], result, mode);
        var calibration = mode == ScanMode.Tree3D && result.Success
            ? new ScanCalibration(result.FocalPixels, result.K1, stops[0].Width, stops[0].Height, result.Cameras.Count(c => c != null))
            : null;
        return new ScanSolution(result, leds, calibration, mode, size);
    }

    /// <summary>Puts a successful solution into the installation (positions, mode, height, calibration; no rescan needed any more).</summary>
    public static void Apply(Installation inst, ScanSolution solution)
    {
        var (mode, size) = (solution.Mode, solution.Size);
        inst.Leds = solution.Leds;
        inst.Mode = mode;
        inst.Calibration = solution.Calibration;
        inst.NeedsRescan = false;
        if (mode == ScanMode.Tree3D) inst.Height = size;
        else if (inst.Leds.Max(l => l.Position.Y) is > 0 and var top) inst.Height = top;
    }

    /// <summary>Where each placed camera stood around the tree (seen from above, around the up axis), in degrees 0..360.</summary>
    public static List<double?> Angles(ReconstructionResult result) =>
        [.. result.Cameras.Select(c => c == null ? (double?)null : (Math.Atan2(c.Position.Z, c.Position.X) * 180 / Math.PI + 360) % 360)];

    /// <summary>The circle around the tree in sectors of <see cref="SectorDegrees"/>: true where a stop is near enough.</summary>
    public static bool[] Coverage(IEnumerable<double?> angles)
    {
        var placed = angles.OfType<double>().ToArray();
        return [.. Enumerable.Range(0, 360 / SectorDegrees).Select(s =>
            placed.Any(a => Math.Abs((a - (s + 0.5) * SectorDegrees + 540) % 360 - 180) <= StopReachDegrees))];
    }
}

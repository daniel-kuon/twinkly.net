using System.Numerics;

namespace LightShow.Scanning;

/// <summary>Frames captured at one camera stop.</summary>
public sealed record StopCapture(GrayImage AllOnStart, GrayImage AllOff, IReadOnlyList<GrayImage> PatternFrames, GrayImage AllOnEnd);

/// <summary>Where one LED was seen in a stop's image.</summary>
public sealed record Observation(Vector2 Pixel, float Quality);

/// <summary>Decoded LED observations of one camera stop.</summary>
public sealed record StopObservations(int Width, int Height, IReadOnlyDictionary<int, Observation> ById, float DriftPixels);

namespace LightShow.Core;

/// <summary>Per-LED color layout a device expects on the wire.</summary>
public enum ColorFormat { Rgb, Rgbw, Aww }

/// <summary>Channels of an amber / warm-white / cold-white LED.</summary>
public enum AwwChannel { Amber, Warm, Cold }

namespace LightShow.Twinkly;

/// <summary>Which wire dialect a device firmware speaks.</summary>
/// <param name="RealtimeUdpVersion">Real-time UDP packet version: 1, 2 or 3 (see <see cref="TwinklyUdp"/>).</param>
/// <param name="NewMovieApi">True if the movie list API (<c>/xled/v1/movies/new</c>, <c>/movies/full</c>) exists.</param>
public sealed record ProtocolProfile(int RealtimeUdpVersion, bool NewMovieApi);

public static class TwinklyProtocol
{
    // Cut-offs from xled-docs (protocol_details "Real time LED operating mode", rest_api movies endpoints).
    private static readonly Version FirstGen2 = new(2, 0, 0);
    private static readonly Version LastUdpV2 = new(2, 4, 6);
    private static readonly Version FirstUdpV3 = new(2, 4, 14);
    private static readonly Version FirstMovieList = new(2, 5, 6);

    /// <summary>Whether xled-docs says how this firmware talks. False for a version that does not parse, lies between the
    /// documented v2 and v3 firmwares, or is beyond generation II (major version above 2): <see cref="ForFirmware"/> then
    /// only guesses.</summary>
    public static bool IsKnown(string version) =>
        Version.TryParse(version, out var v) && v.Major <= 2 && (v <= LastUdpV2 || v >= FirstUdpV3);

    /// <summary>Unparseable or unknown-new versions get the newest profile (see <see cref="IsKnown"/>); never throws.</summary>
    public static ProtocolProfile ForFirmware(string version)
    {
        if (!Version.TryParse(version, out var v))
            return new ProtocolProfile(3, true);

        // xled-docs: v2 "until 2.4.6 (including)", v3 "from 2.4.14". Versions in between are undocumented; treated as v3.
        int udp = v < FirstGen2 ? 1 : v <= LastUdpV2 ? 2 : 3;
        return new ProtocolProfile(udp, v >= FirstMovieList);
    }
}

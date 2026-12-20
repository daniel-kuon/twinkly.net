namespace LightShow.Twinkly;

/// <summary>Builds real-time frame datagrams (sent to <see cref="Port"/>). Layouts per xled-docs.</summary>
public static class TwinklyUdp
{
    public const int Port = 7777;
    public const int TokenLength = 8;
    public const int V3FragmentSize = 900;

    /// <param name="version">Real-time UDP version, 1..3.</param>
    /// <param name="token8">Authentication token as 8 raw bytes (base64-decoded).</param>
    /// <param name="frameBytes">One frame, already encoded for the device's LED profile.</param>
    /// <param name="ledCount">Number of LEDs in the frame; only v1 puts it on the wire (one byte).</param>
    public static IReadOnlyList<byte[]> BuildPackets(int version, ReadOnlySpan<byte> token8, ReadOnlySpan<byte> frameBytes, int ledCount)
    {
        if (token8.Length != TokenLength)
            throw new ArgumentException($"Token must be {TokenLength} bytes, got {token8.Length}.", nameof(token8));

        switch (version)
        {
            case 1: // [1, token(8), ledCount, frame]
                if (ledCount is < 0 or > byte.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(ledCount), ledCount, "UDP v1 carries the LED count in one byte.");
                return [[1, .. token8, (byte)ledCount, .. frameBytes]];

            case 2: // [2, token(8), 0, frame]
                return [[2, .. token8, 0, .. frameBytes]];

            case 3: // [3, token(8), 0, 0, fragmentIndex, <=900 bytes], fragment index is one byte
                int count = (frameBytes.Length + V3FragmentSize - 1) / V3FragmentSize;
                if (count > byte.MaxValue + 1)
                    throw new ArgumentException($"Frame of {frameBytes.Length} bytes needs more than 256 fragments.", nameof(frameBytes));
                var packets = new byte[count][];
                for (int i = 0; i < count; i++)
                {
                    int start = i * V3FragmentSize;
                    var fragment = frameBytes.Slice(start, Math.Min(V3FragmentSize, frameBytes.Length - start));
                    packets[i] = [3, .. token8, 0, 0, (byte)i, .. fragment];
                }
                return packets;

            default:
                throw new ArgumentOutOfRangeException(nameof(version), version, "Real-time UDP version must be 1, 2 or 3.");
        }
    }
}

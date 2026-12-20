using LightShow.Twinkly;

namespace LightShow.Twinkly.Tests;

public class ProtocolTests
{
    private static readonly byte[] Token = [10, 11, 12, 13, 14, 15, 16, 17];

    [Theory]
    [InlineData("2.11.0", 3, true)]   // our real device
    [InlineData("1.99.24", 1, false)] // generation I
    [InlineData("2.3.5", 2, false)]
    [InlineData("2.4.6", 2, false)]   // last v2 firmware per xled-docs
    [InlineData("2.4.14", 3, false)]  // first v3 firmware per xled-docs
    [InlineData("2.5.5", 3, false)]
    [InlineData("2.5.6", 3, true)]    // movies list API introduced
    [InlineData("99.0.0", 3, true)]
    [InlineData("garbage", 3, true)]
    [InlineData("", 3, true)]
    public void ForFirmware_maps_version_to_profile(string fw, int udp, bool newMovieApi) =>
        Assert.Equal(new ProtocolProfile(udp, newMovieApi), TwinklyProtocol.ForFirmware(fw));

    [Fact]
    public void V3_fragments_frame_into_900_byte_packets()
    {
        var frame = Enumerable.Range(0, 1200).Select(i => (byte)i).ToArray();

        var packets = TwinklyUdp.BuildPackets(3, Token, frame, 400);

        Assert.Equal(2, packets.Count);
        Assert.Equal([3, .. Token, 0, 0, 0, .. frame[..900]], packets[0]);
        Assert.Equal([3, .. Token, 0, 0, 1, .. frame[900..]], packets[1]);
        Assert.Equal(12 + 900, packets[0].Length);
        Assert.Equal(12 + 300, packets[1].Length);
    }

    [Fact]
    public void V3_exact_multiple_has_no_empty_trailing_packet() =>
        Assert.Equal(2, TwinklyUdp.BuildPackets(3, Token, new byte[1800], 600).Count);

    [Fact]
    public void V1_is_single_packet_with_led_count()
    {
        byte[] frame = [1, 2, 3, 4, 5, 6];

        var packets = TwinklyUdp.BuildPackets(1, Token, frame, 2);

        Assert.Equal([1, .. Token, 2, .. frame], Assert.Single(packets));
    }

    [Fact]
    public void V2_is_single_packet_with_zero_byte()
    {
        var frame = Enumerable.Range(0, 1200).Select(i => (byte)i).ToArray();

        var packets = TwinklyUdp.BuildPackets(2, Token, frame, 400);

        Assert.Equal([2, .. Token, 0, .. frame], Assert.Single(packets));
    }

    [Fact]
    public void Rejects_bad_input()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TwinklyUdp.BuildPackets(4, Token, new byte[3], 1));
        Assert.Throws<ArgumentException>(() => TwinklyUdp.BuildPackets(3, new byte[7], new byte[3], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TwinklyUdp.BuildPackets(1, Token, new byte[900], 300));
    }
}

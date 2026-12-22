using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using LightShow.Core;

namespace LightShow.Twinkly;

/// <summary>Finds Twinkly devices by UDP broadcast (xled-docs "Discovery protocol").</summary>
public sealed class TwinklyDiscovery : IDeviceDiscovery
{
    public const int Port = 5555;
    public const string Driver = "twinkly";
    private static readonly byte[] Probe = [1, .. "discover"u8];

    public async IAsyncEnumerable<DiscoveredDevice> DiscoverAsync(TimeSpan timeout, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        // The limited broadcast leaves on the default interface only, so every IPv4 subnet is also addressed directly.
        foreach (var target in BroadcastAddresses().Prepend(IPAddress.Broadcast).Distinct())
        {
            try
            {
                await udp.SendAsync(Probe, new IPEndPoint(target, Port), ct);
            }
            catch (SocketException)
            {
                // unreachable interface: the others may still answer
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var seen = new HashSet<string>();
        while (true)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                yield break; // timeout: discovery is over
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue; // Windows reports an ICMP "port unreachable" from some probed host here; keep listening
            }

            if (TryParseReply(result.Buffer, result.RemoteEndPoint.Address, out var device) && seen.Add(device.Address))
                yield return device;
        }
    }

    private static IEnumerable<IPAddress> BroadcastAddresses() =>
        from nic in NetworkInterface.GetAllNetworkInterfaces()
        where nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
        from a in nic.GetIPProperties().UnicastAddresses
        where a.Address.AddressFamily == AddressFamily.InterNetwork
        select new IPAddress(BitConverter.ToUInt32(a.Address.GetAddressBytes()) | ~BitConverter.ToUInt32(a.IPv4Mask.GetAddressBytes()));

    /// <summary>Reply layout: IP octets in reverse order (4), "OK" (2), device id, 0 terminator.</summary>
    /// <param name="from">Who sent the reply. A reply that names another address is dropped: any host on the network
    /// could otherwise point the app at a third one. The name is cut to one line of 64 characters.</param>
    internal static bool TryParseReply(ReadOnlySpan<byte> reply, IPAddress from, [NotNullWhen(true)] out DiscoveredDevice? device)
    {
        device = null;
        if (reply.Length < 6 || !reply.Slice(4, 2).SequenceEqual("OK"u8))
            return false;
        var named = new IPAddress([reply[3], reply[2], reply[1], reply[0]]);
        if (!named.Equals(from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from))
            return false;

        string name = NetText.OneLine(Encoding.UTF8.GetString(reply[6..]).TrimEnd('\0'), 64).Trim();
        device = new DiscoveredDevice(Driver, named.ToString(), name);
        return true;
    }
}

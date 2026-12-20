namespace LightShow.Core;

public sealed record DiscoveredDevice(string Driver, string Address, string Name);

public interface IDeviceDiscovery
{
    IAsyncEnumerable<DiscoveredDevice> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default);
}
